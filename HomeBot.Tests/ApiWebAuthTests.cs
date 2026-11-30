using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

public sealed class ApiWebAuthTests : IDisposable
{
    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly WebApplication _app;
    private readonly HttpClient _client;
    private readonly string? _restoreJwtSecret;
    private const string StaticToken = "static-api-token";
    private const string JwtSecret = "0123456789abcdef0123456789abcdef"; // 32 chars

    public ApiWebAuthTests()
    {
        _restoreJwtSecret = Environment.GetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET");
        Environment.SetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET", JwtSecret);

        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_webauth_{Guid.NewGuid():N}.db");
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);

        var sc = new ServiceCollection();
        sc.AddHomeBotApiTestServices(_dbPath);
        _services = sc.BuildServiceProvider();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development"
        });

        HomeBotApiHost.AddApiCors(builder);
        builder.AddPhase3Services(
            maxRequestBodyBytes: 65536,
            mutationPermitsPerMinute: 100_000,
            authLoginPerMinute: 100_000,
            oauthConsumePerMinute: 100_000,
            oauthBrowserPerMinute: 100_000,
            authAccountWritePerMinute: 100_000,
            discordStatusPollPerMinute: 100_000,
            authRefreshPerMinute: 100_000);
        builder.WebHost.UseTestServer();

        _app = builder.Build();
        HomeBotApiHost.Configure(_app, _services, StaticToken);

        _app.StartAsync().GetAwaiter().GetResult();
        _client = _app.GetTestClient();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET", _restoreJwtSecret);

        try
        {
            _app.StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // ignore
        }

        try
        {
            _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            // ignore
        }

        _services.Dispose();

        try
        {
            if (File.Exists(_dbPath))
                File.Delete(_dbPath);
        }
        catch
        {
            // ignore
        }
    }

    [Fact]
    public async Task Bootstrap_login_jwt_then_buy_tag_catalog_works()
    {
        using var naked = _app.GetTestClient();

        var boot = await naked.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new { username = "alice", password = "password1x", discordUserId = "100001" });

        Assert.Equal(HttpStatusCode.OK, boot.StatusCode);

        var login = await naked.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "alice", password = "password1x" });

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var doc = await login.Content.ReadFromJsonAsync<JsonElement>();
        var jwt = doc.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrEmpty(jwt));

        using var jwtClient = _app.GetTestClient();
        jwtClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt!);

        var me = await jwtClient.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        var meDoc = await me.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("webUser", meDoc.GetProperty("kind").GetString());
        Assert.Equal("alice", meDoc.GetProperty("username").GetString());
        Assert.Equal("100001", meDoc.GetProperty("discordUserId").GetString());

        var tags = await jwtClient.GetAsync("/api/buy/tags");
        Assert.Equal(HttpStatusCode.OK, tags.StatusCode);
    }

    [Fact]
    public async Task Login_refresh_rotates_and_old_refresh_rejected()
    {
        using var naked = _app.GetTestClient();

        var boot = await naked.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new { username = "refreshy", password = "password1x", discordUserId = "100002" });
        Assert.Equal(HttpStatusCode.OK, boot.StatusCode);

        var login = await naked.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "refreshy", password = "password1x" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginDoc = await login.Content.ReadFromJsonAsync<JsonElement>();
        var rt1 = loginDoc.GetProperty("refreshToken").GetString();
        Assert.False(string.IsNullOrEmpty(rt1));

        var refresh1 = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = rt1 });
        Assert.Equal(HttpStatusCode.OK, refresh1.StatusCode);
        var doc1 = await refresh1.Content.ReadFromJsonAsync<JsonElement>();
        var rt2 = doc1.GetProperty("refreshToken").GetString();
        var jwt2 = doc1.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrEmpty(rt2));
        Assert.NotEqual(rt1, rt2);

        // Past the replay grace window the old token is rejected (within it, see the replay test below).
        AgeConsumedToken(
            rt1!,
            DateTimeOffset.UtcNow - WebRefreshTokenService.ReplayGraceWindow - TimeSpan.FromMinutes(1));

        var replay = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = rt1 });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        using var c = _app.GetTestClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt2!);
        var me = await c.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    [Fact]
    public async Task Concurrent_refresh_with_same_token_has_one_winner_and_one_replacement()
    {
        using var naked = _app.GetTestClient();
        const string username = "concurrent";
        const string password = "password1x";
        using var boot = await naked.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new { username, password, discordUserId = "100003" });
        Assert.Equal(HttpStatusCode.OK, boot.StatusCode);

        using var login = await naked.PostAsJsonAsync("/api/auth/login", new { username, password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var doc = await login.Content.ReadFromJsonAsync<JsonElement>();
        var refreshToken = doc.GetProperty("refreshToken").GetString();
        Assert.False(string.IsNullOrEmpty(refreshToken));

        // Hold the write lock so all eight handlers are already waiting before any write lands.
        // Only the request whose UPDATE marks the row consumed may insert a replacement; the rest
        // began before that consumption, so they are a race and get no replay.
        using var gate = _services.GetRequiredService<DatabaseService>().GetConnection();
        gate.Open();
        using (var begin = gate.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();
        }

        const int requestCount = 8;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, requestCount).Select(async _ =>
        {
            await start.Task;
            using var response = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken });
            return response.StatusCode;
        }).ToArray();
        start.SetResult();

        await Task.Delay(200);

        using (var release = gate.CreateCommand())
        {
            release.CommandText = "ROLLBACK";
            release.ExecuteNonQuery();
        }

        var statuses = await Task.WhenAll(requests);
        Assert.Single(statuses, status => status == HttpStatusCode.OK);
        Assert.Equal(requestCount - 1, statuses.Count(status => status == HttpStatusCode.Unauthorized));

        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM WebRefreshTokens WHERE Username = $u AND ConsumedAt IS NULL";
        count.Parameters.AddWithValue("$u", username);
        Assert.Equal(1, Convert.ToInt32(count.ExecuteScalar()));
    }

    [Fact]
    public async Task Expired_refresh_is_rejected_and_removed()
    {
        var auth = _services.GetRequiredService<WebAuthService>();
        Assert.Null(auth.TryInsertWebUser("expired", "password1x", "100005"));
        var tokens = _services.GetRequiredService<WebRefreshTokenService>();
        var (refreshToken, _) = tokens.IssueForUser("expired", "100005");

        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using (var expire = conn.CreateCommand())
        {
            expire.CommandText = "UPDATE WebRefreshTokens SET ExpiresAt = $e WHERE TokenHash = $h";
            expire.Parameters.AddWithValue("$e", DateTimeOffset.UnixEpoch.ToString("o"));
            expire.Parameters.AddWithValue("$h", WebRefreshTokenService.HashToken(refreshToken));
            Assert.Equal(1, expire.ExecuteNonQuery());
        }

        using var response = await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var doc = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("refresh_invalid", doc.GetProperty("code").GetString());

        using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM WebRefreshTokens";
        Assert.Equal(0, Convert.ToInt32(count.ExecuteScalar()));
    }

    [Fact]
    public async Task Refresh_for_changed_account_revokes_token_without_replacing_it()
    {
        var auth = _services.GetRequiredService<WebAuthService>();
        Assert.Null(auth.TryInsertWebUser("current-name", "password1x", "100004"));
        var tokens = _services.GetRequiredService<WebRefreshTokenService>();
        var (refreshToken, _) = tokens.IssueForUser("old-name", "100004");

        using var response = await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var doc = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("refresh_user_missing", doc.GetProperty("code").GetString());

        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM WebRefreshTokens";
        Assert.Equal(0, Convert.ToInt32(count.ExecuteScalar()));
    }

    [Fact]
    public async Task Lost_response_replay_within_grace_issues_new_session_and_revokes_undelivered_replacement()
    {
        using var naked = _app.GetTestClient();
        var tokenA = await BootstrapAndLoginAsync(naked, "replay", "100010");

        // Rotation commits server-side but the client never receives token B.
        using var first = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var tokenB = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refreshToken").GetString();
        Assert.NotEqual(tokenA, tokenB);

        // The client retries with token A: a fresh, working session instead of a sign-out.
        using var replay = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayDoc = await replay.Content.ReadFromJsonAsync<JsonElement>();
        var tokenC = replayDoc.GetProperty("refreshToken").GetString();
        Assert.NotEqual(tokenA, tokenC);
        Assert.NotEqual(tokenB, tokenC);

        using (var c = _app.GetTestClient())
        {
            c.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", replayDoc.GetProperty("accessToken").GetString()!);
            using var me = await c.GetAsync("/api/auth/me");
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }

        // Token B was never delivered to anyone, so the replay revoked it.
        using (var stale = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenB }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
            Assert.Equal(
                "refresh_invalid",
                (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }

        // Token C is the live session.
        using var next = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenC });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    [Fact]
    public async Task Replay_after_grace_window_is_rejected_without_a_new_token()
    {
        using var naked = _app.GetTestClient();
        var tokenA = await BootstrapAndLoginAsync(naked, "late-replay", "100011");

        using var first = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        AgeConsumedToken(tokenA, DateTimeOffset.UtcNow - WebRefreshTokenService.ReplayGraceWindow - TimeSpan.FromMinutes(1));

        using var replay = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(
            "refresh_invalid",
            (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Lost_response_replay_mints_at_most_one_session_per_consumed_token()
    {
        using var naked = _app.GetTestClient();
        var tokenA = await BootstrapAndLoginAsync(naked, "replay-chain", "100012");

        using var first = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var replay = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);

        using var third = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.Unauthorized, third.StatusCode);
        Assert.Equal(
            "refresh_invalid",
            (await third.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM WebRefreshTokens WHERE Username = $u AND ConsumedAt IS NULL";
        count.Parameters.AddWithValue("$u", "replay-chain");
        Assert.Equal(1, Convert.ToInt32(count.ExecuteScalar()));
    }

    [Fact]
    public async Task Replay_is_rejected_when_the_rotation_replacement_was_already_used()
    {
        using var naked = _app.GetTestClient();
        var tokenA = await BootstrapAndLoginAsync(naked, "replay-used", "100013");

        using var first = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var tokenB = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refreshToken").GetString();

        using var second = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenB });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        using var replay = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(
            "refresh_invalid",
            (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Static_token_still_works_for_buy_tags()
    {
        using var c = _app.GetTestClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", StaticToken);
        var tags = await c.GetAsync("/api/buy/tags");
        Assert.Equal(HttpStatusCode.OK, tags.StatusCode);
    }

    [Fact]
    public async Task Discord_verify_flow_bootstrap_then_login()
    {
        using var naked = _app.GetTestClient();

        var start = await naked.PostAsJsonAsync("/api/auth/discord/start", new { intent = "bootstrap" });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var startDoc = await start.Content.ReadFromJsonAsync<JsonElement>();
        var sessionId = startDoc.GetProperty("sessionId").GetString();
        var code = startDoc.GetProperty("code").GetString();
        Assert.False(string.IsNullOrEmpty(sessionId));
        Assert.False(string.IsNullOrEmpty(code));

        var verifySvc = _services.GetRequiredService<WebAuthDiscordVerificationService>();
        var msg = verifySvc.TryVerifyInDiscord(code!, 555_001u);
        Assert.Contains("Linked", msg, StringComparison.Ordinal);

        var complete = await naked.PostAsJsonAsync(
            "/api/auth/discord/complete-bootstrap",
            new { sessionId, username = "pat", password = "password1x" });
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);

        var login = await naked.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "pat", password = "password1x" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginDoc = await login.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("555001", loginDoc.GetProperty("discordUserId").GetString());
    }

    [Fact]
    public async Task Register_with_pasted_discord_id_is_rejected()
    {
        Environment.SetEnvironmentVariable("HOMEBOT_WEB_INVITE_TOKEN", "household-invite-secret");

        try
        {
            using var naked = _app.GetTestClient();
            var boot = await naked.PostAsJsonAsync(
                "/api/auth/bootstrap",
                new { username = "owner", password = "password1x", discordUserId = "200002" });
            Assert.Equal(HttpStatusCode.OK, boot.StatusCode);

            var reg = await naked.PostAsJsonAsync(
                "/api/auth/register",
                new
                {
                    inviteToken = "household-invite-secret",
                    username = "bob",
                    password = "password1y",
                    discordUserId = "200003"
                });
            Assert.Equal(HttpStatusCode.BadRequest, reg.StatusCode);
            var denied = await reg.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("discord_unverified", denied.GetProperty("code").GetString());

            var login = await naked.PostAsJsonAsync(
                "/api/auth/login",
                new { username = "bob", password = "password1y" });
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOMEBOT_WEB_INVITE_TOKEN", null);
        }
    }

    [Fact]
    public async Task Register_with_verified_session_and_invite_adds_second_user()
    {
        Environment.SetEnvironmentVariable("HOMEBOT_WEB_INVITE_TOKEN", "household-invite-secret");
        try
        {
            using var naked = _app.GetTestClient();
            var boot = await naked.PostAsJsonAsync(
                "/api/auth/bootstrap",
                new { username = "owner2", password = "password1x", discordUserId = "210002" });
            Assert.Equal(HttpStatusCode.OK, boot.StatusCode);

            var start = await naked.PostAsJsonAsync("/api/auth/discord/start", new { intent = "register" });
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);
            var startDoc = await start.Content.ReadFromJsonAsync<JsonElement>();
            var verifySvc = _services.GetRequiredService<WebAuthDiscordVerificationService>();
            Assert.Contains("Linked", verifySvc.TryVerifyInDiscord(startDoc.GetProperty("code").GetString()!, 210_003u), StringComparison.Ordinal);

            var reg = await naked.PostAsJsonAsync(
                "/api/auth/register",
                new
                {
                    inviteToken = "household-invite-secret",
                    username = "cara",
                    password = "password1y",
                    sessionId = startDoc.GetProperty("sessionId").GetString()
                });
            Assert.Equal(HttpStatusCode.OK, reg.StatusCode);

            var login = await naked.PostAsJsonAsync("/api/auth/login", new { username = "cara", password = "password1y" });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var loginDoc = await login.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("210003", loginDoc.GetProperty("discordUserId").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOMEBOT_WEB_INVITE_TOKEN", null);
        }
    }

    [Fact]
    public async Task Duplicate_normalized_discord_id_is_rejected()
    {
        var auth = _services.GetRequiredService<WebAuthService>();
        Assert.Null(auth.TryInsertWebUser("one", "password1x", "300001"));
        var dup = auth.TryInsertWebUser("two", "password1x", "000300001");
        Assert.NotNull(dup);
        var ctx = new DefaultHttpContext { RequestServices = _app.Services };
        ctx.Response.Body = new MemoryStream();
        await dup!.ExecuteAsync(ctx);
        Assert.Equal(409, ctx.Response.StatusCode);
        ctx.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(ctx.Response.Body);
        Assert.Equal("discord_identity_taken", json.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public void Unverified_and_inactive_accounts_are_not_admin()
    {
        var previous = Environment.GetEnvironmentVariable("HOMEBOT_WEB_ADMIN_DISCORD_IDS");
        Environment.SetEnvironmentVariable("HOMEBOT_WEB_ADMIN_DISCORD_IDS", "424242");
        try
        {
            var auth = _services.GetRequiredService<WebAuthService>();
            Assert.Null(auth.TryCreateFirstUser("sneaky", "password1x", "424242", null));
            Assert.False(auth.IsAdmin("sneaky", "424242"));
            Assert.NotNull(auth.TryIssueJwtForWebUserByDiscordId("424242"));
            Assert.False(auth.IsAdmin("sneaky", "424242"));
            Assert.NotNull(auth.TryIssueJwtForWebUserByDiscordId("424242", markDiscordVerified: true));
            Assert.True(auth.IsAdmin("sneaky", "424242"));
            Assert.Null(auth.TryDeactivateUser("sneaky"));
            Assert.False(auth.IsAdmin("sneaky", "424242"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOMEBOT_WEB_ADMIN_DISCORD_IDS", previous);
        }
    }

    [Fact]
    public void Duplicate_discord_ids_block_preflight_without_deleting_rows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"homebot_dupe_{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={path}"))
            {
                conn.Open();
                using var create = conn.CreateCommand();
                create.CommandText = @"
                    CREATE TABLE WebUsers (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Username TEXT NOT NULL,
                        PasswordHash TEXT NOT NULL,
                        DiscordUserId TEXT NOT NULL);
                    INSERT INTO WebUsers (Username, PasswordHash, DiscordUserId) VALUES ('a', 'x', '100');
                    INSERT INTO WebUsers (Username, PasswordHash, DiscordUserId) VALUES ('b', 'x', '000100');";
                create.ExecuteNonQuery();

                var ex = Assert.Throws<InvalidOperationException>(() =>
                    DatabaseSchemaMigrations.RejectDuplicateWebDiscordIdentities(conn));
                Assert.Contains("015_web_verified_identity", ex.Message, StringComparison.Ordinal);
                Assert.Contains("No accounts were changed or deleted", ex.Message, StringComparison.Ordinal);

                using var count = conn.CreateCommand();
                count.CommandText = "SELECT COUNT(*) FROM WebUsers";
                Assert.Equal(2, Convert.ToInt32(count.ExecuteScalar()));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task Logout_with_consumed_token_revokes_its_undelivered_replacement()
    {
        using var naked = _app.GetTestClient();
        var tokenA = await BootstrapAndLoginAsync(naked, "logout-rotate", "100011");

        using var rotated = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var tokenB = (await rotated.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("refreshToken").GetString();
        Assert.NotEqual(tokenA, tokenB);

        // Signing out with the token the tab still holds must not leave the rotation's successor usable.
        using var logout = await naked.PostAsJsonAsync("/api/auth/logout", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);

        using var stale = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenB });
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);

        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM WebRefreshTokens";
        Assert.Equal(0, Convert.ToInt32(count.ExecuteScalar()));
    }

    private async Task<string> BootstrapAndLoginAsync(HttpClient client, string username, string discordId)
    {
        using var boot = await client.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new { username, password = "password1x", discordUserId = discordId });
        Assert.Equal(HttpStatusCode.OK, boot.StatusCode);

        using var login = await client.PostAsJsonAsync(
            "/api/auth/login", new { username, password = "password1x" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refreshToken").GetString();
        Assert.False(string.IsNullOrEmpty(token));
        return token!;
    }

    private void AgeConsumedToken(string token, DateTimeOffset consumedAt)
    {
        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var age = conn.CreateCommand();
        age.CommandText = "UPDATE WebRefreshTokens SET ConsumedAt = $c WHERE TokenHash = $h";
        age.Parameters.AddWithValue("$c", consumedAt.ToString("o"));
        age.Parameters.AddWithValue("$h", WebRefreshTokenService.HashToken(token));
        Assert.Equal(1, age.ExecuteNonQuery());
    }
}
