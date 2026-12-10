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

        using var replay = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = rt1 });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(
            "refresh_invalid",
            (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using (var rows = conn.CreateCommand())
        {
            rows.CommandText = "SELECT TokenHash FROM WebRefreshTokens WHERE ConsumedAt IS NULL";
            using var reader = rows.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(WebRefreshTokenService.HashToken(rt2!), reader.GetString(0));
            Assert.False(reader.Read());
        }
        using (var tombstone = conn.CreateCommand())
        {
            tombstone.CommandText =
                "SELECT COUNT(*) FROM WebRefreshTokens WHERE TokenHash = $h AND ConsumedAt IS NOT NULL";
            tombstone.Parameters.AddWithValue("$h", WebRefreshTokenService.HashToken(rt1!));
            Assert.Equal(1, Convert.ToInt32(tombstone.ExecuteScalar()));
        }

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

        // Queue competing writers behind a held lock; only one may delete the row and replace it.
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
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                var error = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("refresh_invalid", error.GetProperty("code").GetString());
            }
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

        using var tombstone = conn.CreateCommand();
        tombstone.CommandText =
            "SELECT COUNT(*) FROM WebRefreshTokens WHERE TokenHash = $h AND ConsumedAt IS NOT NULL";
        tombstone.Parameters.AddWithValue("$h", WebRefreshTokenService.HashToken(refreshToken!));
        Assert.Equal(1, Convert.ToInt32(tombstone.ExecuteScalar()));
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
    public async Task Expired_refresh_on_deactivated_account_reports_invalid_not_user_missing()
    {
        var auth = _services.GetRequiredService<WebAuthService>();
        Assert.Null(auth.TryInsertWebUser("expired-gone", "password1x", "100006"));
        var tokens = _services.GetRequiredService<WebRefreshTokenService>();
        var (refreshToken, _) = tokens.IssueForUser("expired-gone", "100006");
        Assert.Null(auth.TryDeactivateUser("expired-gone"));

        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using (var expire = conn.CreateCommand())
        {
            expire.CommandText = "UPDATE WebRefreshTokens SET ExpiresAt = $e WHERE TokenHash = $h";
            expire.Parameters.AddWithValue("$e", DateTimeOffset.UnixEpoch.ToString("o"));
            expire.Parameters.AddWithValue("$h", WebRefreshTokenService.HashToken(refreshToken));
            Assert.Equal(1, expire.ExecuteNonQuery());
        }

        using var naked = _app.GetTestClient();
        using var response = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var doc = await response.Content.ReadFromJsonAsync<JsonElement>();
        // Expiry is decided before account eligibility: the row is gone either way.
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
    public async Task Legacy_consumed_refresh_is_rejected_without_revoking_its_replacement()
    {
        using var naked = _app.GetTestClient();
        const string username = "legacy-rotation";
        const string discordId = "100010";
        var tokenA = await BootstrapAndLoginAsync(naked, username, discordId);
        var tokens = _services.GetRequiredService<WebRefreshTokenService>();
        var (tokenB, _) = tokens.IssueForUser(username, discordId);

        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using (var consume = conn.CreateCommand())
        {
            consume.CommandText = @"
                UPDATE WebRefreshTokens SET ConsumedAt = $c, ReplacementTokenHash = $r WHERE TokenHash = $h";
            consume.Parameters.AddWithValue("$c", DateTimeOffset.UtcNow.ToString("o"));
            consume.Parameters.AddWithValue("$r", WebRefreshTokenService.HashToken(tokenB));
            consume.Parameters.AddWithValue("$h", WebRefreshTokenService.HashToken(tokenA));
            Assert.Equal(1, consume.ExecuteNonQuery());
        }

        using var replay = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(
            "refresh_invalid",
            (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using var live = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenB });
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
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
    public async Task Logout_with_rotated_token_revokes_the_session()
    {
        using var naked = _app.GetTestClient();
        var tokenA = await BootstrapAndLoginAsync(naked, "logout-rotate", "100011");

        using var rotated = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var tokenB = (await rotated.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("refreshToken").GetString();
        Assert.False(string.IsNullOrEmpty(tokenB));
        Assert.NotEqual(tokenA, tokenB);

        using var logout = await naked.PostAsJsonAsync("/api/auth/logout", new { refreshToken = tokenB });
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);

        using var stale = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenB });
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        Assert.Equal(
            "refresh_invalid",
            (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // The pair rotation replaced is dead too: an older token cannot resurrect the session.
        using var previous = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.Unauthorized, previous.StatusCode);

        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM WebRefreshTokens WHERE ConsumedAt IS NULL";
        Assert.Equal(0, Convert.ToInt32(count.ExecuteScalar()));

        using var revoked = conn.CreateCommand();
        revoked.CommandText = "SELECT COUNT(*) FROM WebRefreshTokens WHERE TokenHash = $h";
        revoked.Parameters.AddWithValue("$h", WebRefreshTokenService.HashToken(tokenB!));
        Assert.Equal(0, Convert.ToInt32(revoked.ExecuteScalar()));
    }

    [Fact]
    public async Task Refresh_then_in_flight_logout_with_previous_token_invalidates_replacement()
    {
        using var naked = _app.GetTestClient();
        var tokenA = await BootstrapAndLoginAsync(naked, "logout-after-refresh", "100012");

        using var rotated = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var rotatedDoc = await rotated.Content.ReadFromJsonAsync<JsonElement>();
        var accessB = rotatedDoc.GetProperty("accessToken").GetString()!;
        var tokenB = rotatedDoc.GetProperty("refreshToken").GetString()!;

        Assert.Equal(HttpStatusCode.OK, await CheckMeStatusAsync(accessB));

        // Normal in-flight logout carrying the previously read token revokes the replacement too.
        using var logout = await naked.PostAsJsonAsync("/api/auth/logout", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Equal(1L, UndoCount("SELECT TokenVersion FROM WebUsers WHERE Username = 'logout-after-refresh'"));

        Assert.Equal(HttpStatusCode.Unauthorized, await CheckMeStatusAsync(accessB));
        using var nextRefresh = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenB });
        Assert.Equal(HttpStatusCode.Unauthorized, nextRefresh.StatusCode);
        Assert.Equal(
            "refresh_user_missing",
            (await nextRefresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // Repeating logout with either token stays idempotent.
        using var repeatA = await naked.PostAsJsonAsync("/api/auth/logout", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, repeatA.StatusCode);
        using var repeatB = await naked.PostAsJsonAsync("/api/auth/logout", new { refreshToken = tokenB });
        Assert.Equal(HttpStatusCode.OK, repeatB.StatusCode);
        Assert.Equal(1L, UndoCount("SELECT TokenVersion FROM WebUsers WHERE Username = 'logout-after-refresh'"));
    }

    [Fact]
    public async Task Logout_first_then_in_flight_refresh_with_same_token_rejects_refresh()
    {
        using var naked = _app.GetTestClient();
        using var boot = await naked.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new { username = "logout-first", password = "password1x", discordUserId = "100013" });
        Assert.Equal(HttpStatusCode.OK, boot.StatusCode);

        using var login = await naked.PostAsJsonAsync(
            "/api/auth/login", new { username = "logout-first", password = "password1x" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginDoc = await login.Content.ReadFromJsonAsync<JsonElement>();
        var accessA = loginDoc.GetProperty("accessToken").GetString()!;
        var tokenA = loginDoc.GetProperty("refreshToken").GetString()!;

        using var logout = await naked.PostAsJsonAsync("/api/auth/logout", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);

        using var refresh = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenA });
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
        Assert.Equal(
            "refresh_invalid",
            (await refresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckMeStatusAsync(accessA));
        Assert.Equal(1L, UndoCount("SELECT TokenVersion FROM WebUsers WHERE Username = 'logout-first'"));
        Assert.Equal(0L, UndoCount("SELECT COUNT(*) FROM WebRefreshTokens WHERE ConsumedAt IS NULL"));
    }

    [Fact]
    public async Task Logout_grace_bounds_and_tombstone_pruning_do_not_disturb_active_session()
    {
        using var naked = _app.GetTestClient();
        var token1 = await BootstrapAndLoginAsync(naked, "grace-bounds", "100014");

        using var r1 = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = token1 });
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        var d1 = await r1.Content.ReadFromJsonAsync<JsonElement>();
        var access2 = d1.GetProperty("accessToken").GetString()!;
        var token2 = d1.GetProperty("refreshToken").GetString()!;

        // DeleteByPlain preserves rotation tombstones while still removing live rows.
        var tokens = _services.GetRequiredService<WebRefreshTokenService>();
        tokens.DeleteByPlain(token1);
        Assert.Equal(1L, UndoCount($"SELECT COUNT(*) FROM WebRefreshTokens WHERE TokenHash = '{WebRefreshTokenService.HashToken(token1)}'"));
        var (ephemeralLive, _) = tokens.IssueForUser("grace-bounds", "100014");
        tokens.DeleteByPlain(ephemeralLive);
        Assert.Equal(0L, UndoCount($"SELECT COUNT(*) FROM WebRefreshTokens WHERE TokenHash = '{WebRefreshTokenService.HashToken(ephemeralLive)}'"));

        // Past the 2-minute grace window, the spent token does not disturb the active session.
        using (var conn = _services.GetRequiredService<DatabaseService>().GetConnection())
        {
            conn.Open();
            using var age = conn.CreateCommand();
            age.CommandText = "UPDATE WebRefreshTokens SET ConsumedAt = $c WHERE TokenHash = $h";
            age.Parameters.AddWithValue(
                "$c",
                (DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1))
                    .ToString("o"));
            age.Parameters.AddWithValue("$h", WebRefreshTokenService.HashToken(token1));
            Assert.Equal(1, age.ExecuteNonQuery());
        }

        using var agedLogout = await naked.PostAsJsonAsync("/api/auth/logout", new { refreshToken = token1 });
        Assert.Equal(HttpStatusCode.OK, agedLogout.StatusCode);
        Assert.Equal(0L, UndoCount("SELECT TokenVersion FROM WebUsers WHERE Username = 'grace-bounds'"));
        Assert.Equal(HttpStatusCode.OK, await CheckMeStatusAsync(access2));

        // Within 2 minutes of rotation but past original ExpiresAt, logout does not disturb the active session.
        using var r2 = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = token2 });
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        var d2 = await r2.Content.ReadFromJsonAsync<JsonElement>();
        var access3 = d2.GetProperty("accessToken").GetString()!;
        var token3 = d2.GetProperty("refreshToken").GetString()!;

        using (var conn = _services.GetRequiredService<DatabaseService>().GetConnection())
        {
            conn.Open();
            using var expire = conn.CreateCommand();
            expire.CommandText = "UPDATE WebRefreshTokens SET ExpiresAt = $e WHERE TokenHash = $h";
            expire.Parameters.AddWithValue("$e", DateTimeOffset.UtcNow.AddSeconds(-1).ToString("o"));
            expire.Parameters.AddWithValue("$h", WebRefreshTokenService.HashToken(token2));
            Assert.Equal(1, expire.ExecuteNonQuery());
        }

        using var expiredLogout = await naked.PostAsJsonAsync("/api/auth/logout", new { refreshToken = token2 });
        Assert.Equal(HttpStatusCode.OK, expiredLogout.StatusCode);
        Assert.Equal(0L, UndoCount("SELECT TokenVersion FROM WebUsers WHERE Username = 'grace-bounds'"));
        Assert.Equal(HttpStatusCode.OK, await CheckMeStatusAsync(access3));

        // Successful rotation prunes aged tombstones while retaining the freshly rotated tombstone.
        using var r3 = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = token3 });
        Assert.Equal(HttpStatusCode.OK, r3.StatusCode);
        var token4 = (await r3.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refreshToken").GetString()!;

        using (var conn = _services.GetRequiredService<DatabaseService>().GetConnection())
        {
            conn.Open();
            using var age = conn.CreateCommand();
            age.CommandText = "UPDATE WebRefreshTokens SET ConsumedAt = $c WHERE TokenHash = $h";
            age.Parameters.AddWithValue(
                "$c",
                (DateTimeOffset.UtcNow - WebRefreshTokenService.RotatedLogoutGraceWindow - TimeSpan.FromSeconds(5))
                    .ToString("o"));
            age.Parameters.AddWithValue("$h", WebRefreshTokenService.HashToken(token3));
            Assert.Equal(1, age.ExecuteNonQuery());
        }

        using var r4 = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = token4 });
        Assert.Equal(HttpStatusCode.OK, r4.StatusCode);
        Assert.Equal(0L, UndoCount($"SELECT COUNT(*) FROM WebRefreshTokens WHERE TokenHash = '{WebRefreshTokenService.HashToken(token3)}'"));
        Assert.Equal(1L, UndoCount($"SELECT COUNT(*) FROM WebRefreshTokens WHERE TokenHash = '{WebRefreshTokenService.HashToken(token4)}' AND ConsumedAt IS NOT NULL"));
    }

    [Fact]
    public async Task Stale_generation_and_legacy_null_stamp_tombstones_do_not_disturb_active_session()
    {
        using var naked = _app.GetTestClient();
        var token1 = await BootstrapAndLoginAsync(naked, "stale-gen", "100015");

        using var r1 = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = token1 });
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        var token2 = (await r1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refreshToken").GetString()!;

        // Sign out generation 0 with the live token, leaving token1 as a recent generation-0 tombstone.
        using var logout = await naked.PostAsJsonAsync("/api/auth/logout", new { refreshToken = token2 });
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Equal(1L, UndoCount("SELECT TokenVersion FROM WebUsers WHERE Username = 'stale-gen'"));

        // Re-login into generation 1.
        using var relogin = await naked.PostAsJsonAsync(
            "/api/auth/login", new { username = "stale-gen", password = "password1x" });
        Assert.Equal(HttpStatusCode.OK, relogin.StatusCode);
        var reloginDoc = await relogin.Content.ReadFromJsonAsync<JsonElement>();
        var accessNew = reloginDoc.GetProperty("accessToken").GetString()!;
        var tokenNew = reloginDoc.GetProperty("refreshToken").GetString()!;

        // The recent generation-0 tombstone must not disturb generation 1.
        using var staleLogout = await naked.PostAsJsonAsync("/api/auth/logout", new { refreshToken = token1 });
        Assert.Equal(HttpStatusCode.OK, staleLogout.StatusCode);
        Assert.Equal(1L, UndoCount("SELECT TokenVersion FROM WebUsers WHERE Username = 'stale-gen'"));
        Assert.Equal(HttpStatusCode.OK, await CheckMeStatusAsync(accessNew));

        // Rotate generation 1 and clear TokenStamp to simulate a legacy null-stamp tombstone.
        using var r2 = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenNew });
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        var d2 = await r2.Content.ReadFromJsonAsync<JsonElement>();
        var accessNext = d2.GetProperty("accessToken").GetString()!;
        var tokenNext = d2.GetProperty("refreshToken").GetString()!;

        using (var conn = _services.GetRequiredService<DatabaseService>().GetConnection())
        {
            conn.Open();
            using var clear = conn.CreateCommand();
            clear.CommandText = "UPDATE WebRefreshTokens SET TokenStamp = NULL WHERE TokenHash = $h";
            clear.Parameters.AddWithValue("$h", WebRefreshTokenService.HashToken(tokenNew));
            Assert.Equal(1, clear.ExecuteNonQuery());
        }

        using var legacyLogout = await naked.PostAsJsonAsync("/api/auth/logout", new { refreshToken = tokenNew });
        Assert.Equal(HttpStatusCode.OK, legacyLogout.StatusCode);
        Assert.Equal(1L, UndoCount("SELECT TokenVersion FROM WebUsers WHERE Username = 'stale-gen'"));
        Assert.Equal(HttpStatusCode.OK, await CheckMeStatusAsync(accessNext));

        using var stillLive = await naked.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokenNext });
        Assert.Equal(HttpStatusCode.OK, stillLive.StatusCode);
    }

    private async Task<HttpStatusCode> CheckMeStatusAsync(string accessToken)
    {
        using var c = _app.GetTestClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var res = await c.GetAsync("/api/auth/me");
        return res.StatusCode;
    }

    private const ulong UndoOwnerId = 100_021;
    private const ulong UndoOtherId = 100_022;

    private async Task<HttpClient> UndoJwtClientAsync()
    {
        using var naked = _app.GetTestClient();
        using var boot = await naked.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new { username = "undo-owner", password = "password1x", discordUserId = UndoOwnerId.ToString() });
        Assert.Equal(HttpStatusCode.OK, boot.StatusCode);
        using var login = await naked.PostAsJsonAsync(
            "/api/auth/login", new { username = "undo-owner", password = "password1x" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var jwt = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        var c = _app.GetTestClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt!);
        return c;
    }

    private void LogBuyDelete(ulong user, int buyId, string name) =>
        _services.GetRequiredService<UndoService>().LogAction(
            user, "delete", "buy", buyId,
            JsonSerializer.Serialize(new BuyUndoModel { Name = name, Quantity = "1", Status = "active" }));

    private long UndoCount(string sql)
    {
        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task Undo_with_jwt_uses_own_actor_without_query()
    {
        using var jwtClient = await UndoJwtClientAsync();
        LogBuyDelete(UndoOwnerId, 8101, "OwnMilk");

        using var res = await jwtClient.PostAsync("/api/undo", null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True((await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("undone").GetBoolean());
        Assert.Equal(1, UndoCount("SELECT COUNT(*) FROM BuyItems WHERE Id = 8101"));
        Assert.Equal(0, UndoCount($"SELECT COUNT(*) FROM ActionLog WHERE UserId = {UndoOwnerId}"));
    }

    [Fact]
    public async Task Undo_with_jwt_and_matching_actor_query_works()
    {
        using var jwtClient = await UndoJwtClientAsync();
        LogBuyDelete(UndoOwnerId, 8201, "OwnBread");

        using var res = await jwtClient.PostAsync($"/api/undo?actorUserId={UndoOwnerId}", null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(1, UndoCount("SELECT COUNT(*) FROM BuyItems WHERE Id = 8201"));
    }

    [Fact]
    public async Task Undo_with_jwt_and_mismatched_actor_is_forbidden_and_changes_nothing()
    {
        using var jwtClient = await UndoJwtClientAsync();
        LogBuyDelete(UndoOwnerId, 8301, "OwnEggs");
        LogBuyDelete(UndoOtherId, 8302, "OtherEggs");

        foreach (var bad in new[] { UndoOtherId.ToString(), "not-a-number", "0" })
        {
            using var res = await jwtClient.PostAsync($"/api/undo?actorUserId={bad}", null);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal(
                "actor_mismatch",
                (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }

        Assert.Equal(0, UndoCount("SELECT COUNT(*) FROM BuyItems WHERE Id IN (8301, 8302)"));
        Assert.Equal(1, UndoCount($"SELECT COUNT(*) FROM ActionLog WHERE UserId = {UndoOwnerId}"));
        Assert.Equal(1, UndoCount($"SELECT COUNT(*) FROM ActionLog WHERE UserId = {UndoOtherId}"));
    }

    [Fact]
    public async Task Undo_with_static_token_still_uses_actor_query()
    {
        LogBuyDelete(UndoOtherId, 8401, "StaticMilk");
        using var c = _app.GetTestClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", StaticToken);

        using var res = await c.PostAsync($"/api/undo?actorUserId={UndoOtherId}", null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(1, UndoCount("SELECT COUNT(*) FROM BuyItems WHERE Id = 8401"));

        using var missing = await c.PostAsync("/api/undo", null);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [Fact]
    public async Task Undo_without_credentials_is_rejected()
    {
        LogBuyDelete(UndoOtherId, 8501, "NoAuth");
        using var naked = _app.GetTestClient();

        using var res = await naked.PostAsync($"/api/undo?actorUserId={UndoOtherId}", null);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Equal(0, UndoCount("SELECT COUNT(*) FROM BuyItems WHERE Id = 8501"));
        Assert.Equal(1, UndoCount($"SELECT COUNT(*) FROM ActionLog WHERE UserId = {UndoOtherId}"));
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
}
