using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

public sealed class ApiSecurityHardeningTests : IDisposable
{
    private const string Secret = "api-security-test-secret-at-least-32-bytes";
    private const string User = "session-user";
    private const string Password = "password1x";
    private const string Actor = "100101";
    private const string OtherActor = "100102";
    private readonly string? _originalSecret = Environment.GetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET");

    public ApiSecurityHardeningTests() => Environment.SetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET", Secret);

    public void Dispose() => Environment.SetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET", _originalSecret);

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("127.0.0.2", false)]
    [InlineData("203.0.113.7", false)]
    public async Task Only_the_loopback_proxy_controls_client_ip_and_scheme(string peer, bool trusted)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        HomeBotApiHost.AddApiCors(builder);
        builder.AddPhase3Services(authLoginPerMinute: 1);
        await using var app = builder.Build();
        HomeBotApiHost.Configure(app, app.Services, HomeBotIntegrationTestHost.DefaultToken);
        app.MapGet("/client-info", (HttpContext http) =>
        {
            http.Response.Headers["Test-Client-Ip"] = http.Connection.RemoteIpAddress?.ToString();
            http.Response.Headers["Test-Scheme"] = http.Request.Scheme;
            return Results.Ok();
        }).RequireRateLimiting("auth_login");
        await app.StartAsync();

        Task<HttpContext> Send(string clientIp) => app.GetTestServer().SendAsync(http =>
        {
            http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            http.Request.Method = "GET";
            http.Request.Scheme = "http";
            http.Request.Path = "/client-info";
            http.Request.Headers["X-Forwarded-For"] = $"192.0.2.8, {clientIp}";
            http.Request.Headers["X-Forwarded-Proto"] = "https";
        });

        var first = await Send("198.51.100.12");
        Assert.Equal(StatusCodes.Status200OK, first.Response.StatusCode);
        Assert.Equal(trusted ? "198.51.100.12" : peer, first.Response.Headers["Test-Client-Ip"].ToString());
        Assert.Equal(trusted ? "https" : "http", first.Response.Headers["Test-Scheme"].ToString());
        Assert.Equal(StatusCodes.Status429TooManyRequests, (await Send("198.51.100.12")).Response.StatusCode);
        Assert.Equal(trusted ? StatusCodes.Status200OK : StatusCodes.Status429TooManyRequests,
            (await Send("198.51.100.13")).Response.StatusCode);
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("reset")]
    [InlineData("disable")]
    public async Task Revocation_invalidates_active_access_and_refresh_credentials(string operation)
    {
        using var host = new HomeBotIntegrationTestHost();
        var auth = host.Services.GetRequiredService<WebAuthService>();
        Assert.Null(auth.TryInsertWebUser(User, Password, Actor));
        var first = await LoginAsync(host.Client, Password);
        var other = await LoginAsync(host.Client, Password);
        Assert.Equal(HttpStatusCode.OK, await CheckAccessAsync(host.Client, first.Access));
        Assert.Equal(HttpStatusCode.OK, await CheckAccessAsync(host.Client, other.Access));
        Assert.Equal(0L, Scalar(host, "SELECT TokenVersion FROM WebUsers"));

        const string newPassword = "password2x";
        if (operation == "logout")
        {
            using var result = await host.Client.PostAsJsonAsync("/api/auth/logout", new { refreshToken = first.Refresh });
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        }
        else if (operation == "reset")
            Assert.Null(auth.TryResetPassword(User, newPassword));
        else
            Assert.Null(auth.TryDeactivateUser(User));

        Assert.Equal(1L, Scalar(host, "SELECT TokenVersion FROM WebUsers"));
        foreach (var credentials in new[] { first, other })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await CheckAccessAsync(host.Client, credentials.Access));
            using var refresh = await host.Client.PostAsJsonAsync(
                "/api/auth/refresh", new { refreshToken = credentials.Refresh });
            Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
        }

        if (operation == "disable")
        {
            using var rejected = await host.Client.PostAsJsonAsync("/api/auth/login", new { username = User, password = Password });
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            Assert.Equal(1L, Scalar(host, "UPDATE WebUsers SET IsActive = 1; SELECT changes()"));
            Assert.Equal(HttpStatusCode.Unauthorized, await CheckAccessAsync(host.Client, first.Access));
        }

        var fresh = await LoginAsync(host.Client, operation == "reset" ? newPassword : Password);
        Assert.Equal(HttpStatusCode.OK, await CheckAccessAsync(host.Client, fresh.Access));
        using var refreshed = await host.Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = fresh.Refresh });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var refreshedBody = await refreshed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.OK, await CheckAccessAsync(host.Client, refreshedBody.GetProperty("accessToken").GetString()!));
    }

    [Fact]
    public async Task Refresh_rotated_before_reset_cannot_be_upgraded_to_the_new_generation()
    {
        using var host = new HomeBotIntegrationTestHost();
        var auth = host.Services.GetRequiredService<WebAuthService>();
        Assert.Null(auth.TryInsertWebUser(User, Password, Actor));
        var credentials = await LoginAsync(host.Client, Password);
        var tokens = host.Services.GetRequiredService<WebRefreshTokenService>();
        var rotated = tokens.TryConsumeAndReplace(credentials.Refresh, out _, out var stamp);
        Assert.True(rotated.HasValue);

        Assert.Null(auth.TryResetPassword(User, "password2x"));
        Assert.Null(auth.TryIssueJwtForWebUserByDiscordId(Actor, out _, expectedTokenStamp: stamp));
        using var refresh = await host.Client.PostAsJsonAsync(
            "/api/auth/refresh", new { refreshToken = rotated.Value.PlainToken });
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
    }

    [Fact]
    public async Task Legacy_and_deleted_account_tokens_cannot_authenticate()
    {
        using var host = new HomeBotIntegrationTestHost();
        var auth = host.Services.GetRequiredService<WebAuthService>();
        Assert.Null(auth.TryInsertWebUser(User, Password, Actor));
        var credentials = await LoginAsync(host.Client, Password);
        var legacy = HomeBotJwtTokens.CreateAccessToken(User, Actor, Secret);
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAccessAsync(host.Client, legacy));
        Assert.Equal(1L, Scalar(host, "DELETE FROM WebUsers; SELECT changes()"));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAccessAsync(host.Client, credentials.Access));
        Assert.Null(auth.TryInsertWebUser(User, Password, Actor));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAccessAsync(host.Client, credentials.Access));
        using var refresh = await host.Client.PostAsJsonAsync(
            "/api/auth/refresh", new { refreshToken = credentials.Refresh });
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
        var fresh = await LoginAsync(host.Client, Password);
        Assert.Equal(HttpStatusCode.OK, await CheckAccessAsync(host.Client, fresh.Access));
    }

    [Fact]
    public async Task Mutations_bind_web_actor_and_preserve_static_actor()
    {
        using var host = new HomeBotIntegrationTestHost();
        Assert.Null(host.Services.GetRequiredService<WebAuthService>().TryInsertWebUser(User, Password, Actor));
        var credentials = await LoginAsync(host.Client, Password);
        using var web = host.App.GetTestClient();
        web.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credentials.Access);

        using var omitted = await web.PostAsJsonAsync("/api/buy/items", new { name = "Omitted actor" });
        Assert.Equal(HttpStatusCode.Created, omitted.StatusCode);
        using var matching = await web.PostAsJsonAsync($"/api/buy/items?actorUserId={Actor}", new { name = "Matched actor" });
        Assert.Equal(HttpStatusCode.Created, matching.StatusCode);
        Assert.Equal(2L, Scalar(host, "SELECT COUNT(*) FROM BuyItems WHERE CreatedBy = 100101"));

        using var mismatch = await web.PostAsJsonAsync(
            $"/api/buy/items?actorUserId={OtherActor}", new { name = "Wrong actor" });
        Assert.Equal(HttpStatusCode.Forbidden, mismatch.StatusCode);
        using var budgetMismatch = await web.PostAsJsonAsync(
            $"/api/budget/categories?actorUserId={OtherActor}", new { name = "Wrong budget actor" });
        Assert.Equal(HttpStatusCode.Forbidden, budgetMismatch.StatusCode);
        using var bulkMismatch = await web.PostAsJsonAsync(
            "/api/buy/items/bulk-delete", new { ids = new[] { 1 }, actorUserId = OtherActor });
        Assert.Equal(HttpStatusCode.Forbidden, bulkMismatch.StatusCode);
        Assert.Equal(2L, Scalar(host, "SELECT COUNT(*) FROM BuyItems"));

        using var emptyActor = await web.PostAsJsonAsync("/api/buy/items?actorUserId=", new { name = "Empty query actor" });
        Assert.Equal(HttpStatusCode.Created, emptyActor.StatusCode);

        using var trusted = await host.Client.PostAsJsonAsync(
            $"/api/buy/items?actorUserId={OtherActor}", new { name = "Static actor" });
        Assert.Equal(HttpStatusCode.Created, trusted.StatusCode);
        Assert.Equal(1L, Scalar(host, "SELECT COUNT(*) FROM BuyItems WHERE CreatedBy = 100102"));
        var trustedId = (int)Scalar(host, "SELECT Id FROM BuyItems WHERE CreatedBy = 100102 LIMIT 1");

        using var staticBulk = await host.Client.PostAsJsonAsync(
            $"/api/buy/items/bulk-delete?actorUserId={OtherActor}", new { ids = new[] { trustedId } });
        Assert.Equal(HttpStatusCode.OK, staticBulk.StatusCode);

        using var staticItem = await host.Client.PostAsJsonAsync(
            $"/api/buy/items?actorUserId={OtherActor}", new { name = "Legacy bulk actor" });
        Assert.Equal(HttpStatusCode.Created, staticItem.StatusCode);
        var staticItemId = (int)Scalar(host, "SELECT Id FROM BuyItems WHERE Name = 'Legacy bulk actor' LIMIT 1");
        using var omittedBulk = await host.Client.PostAsJsonAsync(
            "/api/buy/items/bulk-complete", new { ids = new[] { staticItemId } });
        Assert.Equal(HttpStatusCode.OK, omittedBulk.StatusCode);
        Assert.Equal(1, (await omittedBulk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("count").GetInt32());
        Assert.Equal(1L, Scalar(host, $"SELECT COUNT(*) FROM BuyItems WHERE Id = {staticItemId} AND Status = 'completed' AND PurchasedBy = 0"));
        Assert.Equal(1L, Scalar(host, $"SELECT COUNT(*) FROM ActionLog WHERE UserId = 0 AND ActionType = 'complete' AND EntityType = 'buy' AND EntityId = {staticItemId}"));

        using var zeroItem = await host.Client.PostAsJsonAsync(
            $"/api/buy/items?actorUserId={OtherActor}", new { name = "Zero bulk actor" });
        Assert.Equal(HttpStatusCode.Created, zeroItem.StatusCode);
        var zeroItemId = (int)Scalar(host, "SELECT Id FROM BuyItems WHERE Name = 'Zero bulk actor' LIMIT 1");
        using var zeroBulk = await host.Client.PostAsJsonAsync(
            "/api/buy/items/bulk-complete", new { ids = new[] { zeroItemId }, actorUserId = 0 });
        Assert.Equal(HttpStatusCode.OK, zeroBulk.StatusCode);
        Assert.Equal(1, (await zeroBulk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("count").GetInt32());
        Assert.Equal(1L, Scalar(host, $"SELECT COUNT(*) FROM BuyItems WHERE Id = {zeroItemId} AND Status = 'completed' AND PurchasedBy = 0"));
        Assert.Equal(1L, Scalar(host, $"SELECT COUNT(*) FROM ActionLog WHERE UserId = 0 AND ActionType = 'complete' AND EntityType = 'buy' AND EntityId = {zeroItemId}"));

        using var bodyAndQueryItem = await host.Client.PostAsJsonAsync(
            $"/api/buy/items?actorUserId={OtherActor}", new { name = "Body query actor" });
        Assert.Equal(HttpStatusCode.Created, bodyAndQueryItem.StatusCode);
        var bodyAndQueryId = (int)Scalar(host, "SELECT Id FROM BuyItems WHERE Name = 'Body query actor' LIMIT 1");
        using var bodyAndQueryBulk = await host.Client.PostAsJsonAsync(
            $"/api/buy/items/bulk-complete?actorUserId={OtherActor}",
            new { ids = new[] { bodyAndQueryId }, actorUserId = 0 });
        Assert.Equal(HttpStatusCode.OK, bodyAndQueryBulk.StatusCode);
        Assert.Equal(1L, Scalar(host, $"SELECT COUNT(*) FROM BuyItems WHERE Id = {bodyAndQueryId} AND Status = 'completed' AND PurchasedBy = {OtherActor}"));
        Assert.Equal(1L, Scalar(host, $"SELECT COUNT(*) FROM ActionLog WHERE UserId = {OtherActor} AND ActionType = 'complete' AND EntityId = {bodyAndQueryId}"));

        using var queryZeroItem = await host.Client.PostAsJsonAsync(
            $"/api/buy/items?actorUserId={OtherActor}", new { name = "Query zero actor" });
        Assert.Equal(HttpStatusCode.Created, queryZeroItem.StatusCode);
        var queryZeroId = (int)Scalar(host, "SELECT Id FROM BuyItems WHERE Name = 'Query zero actor' LIMIT 1");
        using var queryZeroBulk = await host.Client.PostAsJsonAsync(
            $"/api/buy/items/bulk-complete?actorUserId=0", new { ids = new[] { queryZeroId } });
        Assert.Equal(HttpStatusCode.OK, queryZeroBulk.StatusCode);
        Assert.Equal(1L, Scalar(host, $"SELECT COUNT(*) FROM BuyItems WHERE Id = {queryZeroId} AND PurchasedBy = 0"));

        using var staticNoActor = await host.Client.PostAsJsonAsync(
            "/api/buy/items", new { name = "Actor still required elsewhere" });
        Assert.Equal(HttpStatusCode.BadRequest, staticNoActor.StatusCode);
        Assert.Equal("actor_required", (await staticNoActor.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using var webItem = await web.PostAsJsonAsync("/api/buy/items", new { name = "JWT bulk actor" });
        Assert.Equal(HttpStatusCode.Created, webItem.StatusCode);
        var webItemId = (int)Scalar(host, "SELECT Id FROM BuyItems WHERE Name = 'JWT bulk actor' LIMIT 1");
        using var webBulk = await web.PostAsJsonAsync(
            "/api/buy/items/bulk-complete", new { ids = new[] { webItemId } });
        Assert.Equal(HttpStatusCode.OK, webBulk.StatusCode);
        Assert.Equal(1L, Scalar(host, $"SELECT COUNT(*) FROM BuyItems WHERE Id = {webItemId} AND Status = 'completed' AND PurchasedBy = {Actor}"));
        Assert.Equal(1L, Scalar(host, $"SELECT COUNT(*) FROM ActionLog WHERE UserId = {Actor} AND ActionType = 'complete' AND EntityType = 'buy' AND EntityId = {webItemId}"));
        using var webZeroBodyItem = await web.PostAsJsonAsync("/api/buy/items", new { name = "JWT zero body" });
        Assert.Equal(HttpStatusCode.Created, webZeroBodyItem.StatusCode);
        var webZeroBodyId = (int)Scalar(host, "SELECT Id FROM BuyItems WHERE Name = 'JWT zero body' LIMIT 1");
        using var webZeroBodyBulk = await web.PostAsJsonAsync(
            "/api/buy/items/bulk-complete", new { ids = new[] { webZeroBodyId }, actorUserId = 0 });
        Assert.Equal(HttpStatusCode.OK, webZeroBodyBulk.StatusCode);
        Assert.Equal(1L, Scalar(host, $"SELECT COUNT(*) FROM BuyItems WHERE Id = {webZeroBodyId} AND PurchasedBy = {Actor}"));
        using var webZeroQueryBulk = await web.PostAsJsonAsync(
            "/api/buy/items/bulk-complete?actorUserId=0", new { ids = new[] { webZeroBodyId } });
        Assert.Equal(HttpStatusCode.Forbidden, webZeroQueryBulk.StatusCode);
        Assert.Equal("actor_mismatch", (await webZeroQueryBulk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using var deleteItem = await host.Client.PostAsJsonAsync(
            $"/api/buy/items?actorUserId={OtherActor}", new { name = "Omitted delete actor" });
        Assert.Equal(HttpStatusCode.Created, deleteItem.StatusCode);
        var deleteId = (int)Scalar(host, "SELECT Id FROM BuyItems WHERE Name = 'Omitted delete actor' LIMIT 1");
        using var omittedDelete = await host.Client.PostAsJsonAsync(
            "/api/buy/items/bulk-delete", new { ids = new[] { deleteId } });
        Assert.Equal(HttpStatusCode.OK, omittedDelete.StatusCode);
        Assert.Equal(0L, Scalar(host, $"SELECT COUNT(*) FROM BuyItems WHERE Id = {deleteId}"));

        using var wishlistItem = await host.Client.PostAsJsonAsync(
            $"/api/wishlist/items?actorUserId={OtherActor}", new { name = "Wishlist omitted actor" });
        Assert.Equal(HttpStatusCode.Created, wishlistItem.StatusCode);
        var wishlistId = (int)Scalar(host, "SELECT Id FROM WishlistItems WHERE Name = 'Wishlist omitted actor' LIMIT 1");
        using var wishlistBulk = await host.Client.PostAsJsonAsync(
            "/api/wishlist/items/bulk-complete", new { ids = new[] { wishlistId } });
        Assert.Equal(HttpStatusCode.OK, wishlistBulk.StatusCode);
        Assert.Equal(1L, Scalar(host, $"SELECT COUNT(*) FROM WishlistItems WHERE Id = {wishlistId} AND Status = 'completed'"));
        using var undo = await host.Client.PostAsync($"/api/undo?actorUserId={OtherActor}", null);
        Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
        Assert.True((await undo.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("undone").GetBoolean());
    }

    [Fact]
    public async Task Patch_budget_account_rejects_type_or_currency_change_with_history()
    {
        using var host = new HomeBotIntegrationTestHost();
        var budget = host.Services.GetRequiredService<BudgetService>();
        var actorId = ulong.Parse(OtherActor);
        var accountId = budget.CreateAccount("Checking", "checking", "USD", null, actorId);
        budget.CreateTransaction("expense", "25.00", null, actorId, "2026-01-15", "Coffee", null, null,
            accountId, false, "USD", 1, null, null, actorId);

        using var resp = await host.Client.PatchAsJsonAsync(
            $"/api/budget/accounts/{accountId}?actorUserId={OtherActor}",
            new { accountType = "investment" });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("validation_error", body.GetProperty("code").GetString());
    }

    private static async Task<(string Access, string Refresh)> LoginAsync(HttpClient client, string password)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/login", new { username = User, password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("accessToken").GetString()!, body.GetProperty("refreshToken").GetString()!);
    }

    private static async Task<HttpStatusCode> CheckAccessAsync(HttpClient client, string access)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static long Scalar(HomeBotIntegrationTestHost host, string sql)
    {
        using var conn = host.Services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
