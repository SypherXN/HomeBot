using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

/// <summary>
/// Discord browser sign-in: the state cookie binds a flow to one browser, and the one-time exchange
/// code can be consumed by exactly one caller.
/// </summary>
public sealed class DiscordOAuthTests : IDisposable
{
    private const string JwtSecret = "0123456789abcdef0123456789abcdef"; // 32 chars
    private const string RedirectUri = "https://api.homebot.test/api/auth/discord/oauth/callback";

    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly string? _restoreJwt;
    private readonly string? _restoreClientId;
    private readonly string? _restoreClientSecret;
    private readonly string? _restoreRedirectUri;

    public DiscordOAuthTests()
    {
        _restoreJwt = Environment.GetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET");
        _restoreClientId = Environment.GetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_ID");
        _restoreClientSecret = Environment.GetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_SECRET");
        _restoreRedirectUri = Environment.GetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_REDIRECT_URI");

        Environment.SetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET", JwtSecret);
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_ID", "100000000000000001");
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_SECRET", "client-secret");
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_REDIRECT_URI", RedirectUri);

        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_discord_oauth_{Guid.NewGuid():N}.db");
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);

        var sc = new ServiceCollection();
        sc.AddHomeBotApiTestServices(_dbPath);
        _services = sc.BuildServiceProvider();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET", _restoreJwt);
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_ID", _restoreClientId);
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_SECRET", _restoreClientSecret);
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_REDIRECT_URI", _restoreRedirectUri);

        _services.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(_dbPath))
                File.Delete(_dbPath);
        }
        catch
        {
            // ignore file lock races on Windows
        }
    }

    [Fact]
    public void Start_binds_state_with_short_lived_lax_http_only_cookie()
    {
        var oauth = OAuth();

        var https = new DefaultHttpContext();
        https.Request.Scheme = "https";
        Assert.Null(oauth.TryStartAuthorize(https.Request, out var discordUrl));
        Assert.StartsWith("https://discord.com/api/oauth2/authorize?", discordUrl);

        var cookie = https.Response.Headers.SetCookie.ToString();
        Assert.Contains($"{DiscordOAuthService.StateCookieName}=", cookie);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/api/auth/discord/oauth", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("max-age=600", cookie, StringComparison.OrdinalIgnoreCase);

        // The cookie must not be the state itself (it is an HMAC bound to the signing secret).
        Assert.DoesNotContain(StateFrom(discordUrl), SetCookieValue(https));

        var http = new DefaultHttpContext();
        http.Request.Scheme = "http";
        Assert.Null(oauth.TryStartAuthorize(http.Request, out _));
        Assert.DoesNotContain("secure", http.Response.Headers.SetCookie.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Callback_without_state_cookie_is_invalid_state()
    {
        var oauth = OAuth();

        var start = new DefaultHttpContext();
        start.Request.Scheme = "https";
        Assert.Null(oauth.TryStartAuthorize(start.Request, out var discordUrl));

        var callback = new DefaultHttpContext();
        var result = await oauth.HandleCallbackAsync(
            callback.Request, "discord-code", StateFrom(discordUrl), CancellationToken.None);

        var (status, location) = RedirectOf(result);
        Assert.Equal(302, status);
        Assert.Contains("oauth_error=invalid_state", location);
    }

    [Fact]
    public async Task Callback_with_another_browsers_state_cookie_is_invalid_state_and_clears_it()
    {
        var oauth = OAuth();

        var browserA = new DefaultHttpContext();
        browserA.Request.Scheme = "https";
        Assert.Null(oauth.TryStartAuthorize(browserA.Request, out var urlA));

        var browserB = new DefaultHttpContext();
        browserB.Request.Scheme = "https";
        Assert.Null(oauth.TryStartAuthorize(browserB.Request, out _));

        var callback = new DefaultHttpContext();
        callback.Request.Headers.Cookie = $"{DiscordOAuthService.StateCookieName}={SetCookieValue(browserB)}";
        var result = await oauth.HandleCallbackAsync(
            callback.Request, "discord-code", StateFrom(urlA), CancellationToken.None);

        var (status, location) = RedirectOf(result);
        Assert.Equal(302, status);
        Assert.Contains("oauth_error=invalid_state", location);
        Assert.Contains("max-age=0", callback.Response.Headers.SetCookie.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Callback_exchange_signs_in_and_can_only_be_consumed_once()
    {
        Assert.Null(WebAuth().TryInsertWebUser("alice", "password1x", "100001"));
        var code = CallbackExchangeCode("100001");

        var oauth = OAuth();
        Assert.Null(oauth.TryConsumeExchange(code, out var tokens));
        Assert.NotNull(tokens);
        Assert.Equal("alice", tokens!.Username);
        Assert.True(WebAuth().TryValidateAccessToken(tokens.AccessToken, JwtSecret, out var actor));
        Assert.Equal(100001UL, actor);
        Assert.NotEmpty(tokens.RefreshToken);
        Assert.Equal(1L, CountRows("SELECT COUNT(*) FROM WebRefreshTokens"));

        var loser = oauth.TryConsumeExchange(code, out var second);
        AssertApiError(loser, StatusCodes.Status400BadRequest, "oauth_code_invalid");
        Assert.Null(second);
    }

    [Fact]
    public void Pending_exchange_cannot_sign_in_after_a_password_reset()
    {
        Assert.Null(WebAuth().TryInsertWebUser("alice", "password1x", "100001"));
        var code = CallbackExchangeCode("100001");
        Assert.Null(WebAuth().TryResetPassword("alice", "password2x"));

        AssertRejectedExchange(code);
    }

    [Fact]
    public void Pending_exchange_cannot_sign_in_after_a_session_generation_bump()
    {
        Assert.Null(WebAuth().TryInsertWebUser("alice", "password1x", "100001"));
        var code = CallbackExchangeCode("100001");

        // Logout bumps TokenVersion; that is the generation the exchange was bound to.
        using (var conn = _services.GetRequiredService<DatabaseService>().GetConnection())
        {
            conn.Open();
            using var bump = conn.CreateCommand();
            bump.CommandText = "UPDATE WebUsers SET TokenVersion = TokenVersion + 1 WHERE Username = 'alice'";
            Assert.Equal(1, bump.ExecuteNonQuery());
        }

        AssertRejectedExchange(code);
    }

    [Fact]
    public void Fresh_exchange_after_a_password_reset_still_signs_in()
    {
        Assert.Null(WebAuth().TryInsertWebUser("alice", "password1x", "100001"));
        Assert.Null(WebAuth().TryResetPassword("alice", "password2x"));

        var code = CallbackExchangeCode("100001");
        var err = OAuth().TryConsumeExchange(code, out var tokens);
        Assert.Null(err);
        Assert.NotNull(tokens);
        Assert.Equal("alice", tokens!.Username);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Exchange_without_a_stamp_cannot_sign_in(string? tokenStamp)
    {
        Assert.Null(WebAuth().TryInsertWebUser("alice", "password1x", "100001"));
        InsertExchange("unstamped", "alice", "100001", DateTimeOffset.UtcNow.AddMinutes(2), tokenStamp);

        AssertRejectedExchange("unstamped");
    }

    [Fact]
    public async Task Concurrent_exchange_code_consume_has_exactly_one_winner()
    {
        Assert.Null(WebAuth().TryInsertWebUser("bob", "password1x", "100002"));
        var code = CallbackExchangeCode("100002");

        var oauth = OAuth();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            var err = oauth.TryConsumeExchange(code, out var tokens);
            return (err, tokens);
        })).ToArray();
        start.SetResult();

        var results = await Task.WhenAll(attempts);

        Assert.Single(results, r => r.err is null && r.tokens is not null);
        Assert.Equal(7, results.Count(r => r.err is not null && r.tokens is null));
        foreach (var loser in results.Where(r => r.err is not null))
            AssertApiError(loser.err, StatusCodes.Status400BadRequest, "oauth_code_invalid");
        Assert.Equal(0L, CountExchanges(code));
    }

    [Fact]
    public void Expired_exchange_code_reports_expired_and_is_removed()
    {
        InsertExchange("stale", "alice", "100001", DateTimeOffset.UtcNow.AddMinutes(-1));

        var err = OAuth().TryConsumeExchange("stale", out var tokens);

        AssertApiError(err, StatusCodes.Status400BadRequest, "oauth_code_expired");
        Assert.Null(tokens);
        Assert.Equal(0L, CountExchanges("stale"));
    }

    [Fact]
    public async Task Public_oauth_endpoints_reachable_without_bearer_and_url_points_at_start()
    {
        using var host = new HomeBotIntegrationTestHost();
        using var naked = host.App.GetTestClient();

        var url = await naked.GetAsync("/api/auth/discord/oauth/url");
        Assert.Equal(System.Net.HttpStatusCode.OK, url.StatusCode);
        var doc = await url.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(doc.GetProperty("configured").GetBoolean());
        Assert.Equal(
            "https://api.homebot.test/api/auth/discord/oauth/url/start",
            doc.GetProperty("authorizeUrl").GetString());
    }

    [Fact]
    public async Task Start_endpoint_is_public_even_when_oauth_is_not_configured()
    {
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_ID", null);
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_SECRET", null);
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_REDIRECT_URI", null);

        using var host = new HomeBotIntegrationTestHost();
        using var naked = host.App.GetTestClient();

        // 400 (not 401) proves the route is mapped and the bearer gate whitelists it.
        var start = await naked.GetAsync("/api/auth/discord/oauth/url/start");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, start.StatusCode);
        Assert.Contains("oauth_not_configured", await start.Content.ReadAsStringAsync());
    }

    private DiscordOAuthService OAuth() => _services.GetRequiredService<DiscordOAuthService>();

    private WebAuthService WebAuth() => _services.GetRequiredService<WebAuthService>();

    private string CallbackExchangeCode(string discordUserId)
    {
        // Run the callback's account and storage logic without contacting Discord.
        var (_, location) = RedirectOf(OAuth().CompleteCallback(discordUserId, "https://homebot.test"));
        var code = QueryHelpers.ParseQuery(new Uri(location).Query)["oauth_code"].ToString();
        Assert.NotEmpty(code);
        return code;
    }

    private void AssertRejectedExchange(string code)
    {
        var err = OAuth().TryConsumeExchange(code, out var tokens);
        AssertApiError(err, StatusCodes.Status400BadRequest, "oauth_account_invalid");
        Assert.Null(tokens);
        Assert.Equal(0L, CountExchanges(code));
        Assert.Equal(0L, CountRows("SELECT COUNT(*) FROM WebRefreshTokens"));
    }

    private void InsertExchange(
        string code, string username, string discordUserId, DateTimeOffset expiresAt, string? tokenStamp = null)
    {
        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO WebOAuthExchangeCodes (Code, Username, DiscordUserId, ExpiresAt, TokenStamp)
            VALUES ($c, $u, $d, $e, $stamp)";
        cmd.Parameters.AddWithValue("$c", code);
        cmd.Parameters.AddWithValue("$u", username);
        cmd.Parameters.AddWithValue("$d", discordUserId);
        cmd.Parameters.AddWithValue("$e", expiresAt.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$stamp", (object?)tokenStamp ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private long CountExchanges(string code) =>
        CountRows("SELECT COUNT(*) FROM WebOAuthExchangeCodes WHERE Code = $c", code);

    private long CountRows(string sql, string? code = null)
    {
        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (code is not null)
            cmd.Parameters.AddWithValue("$c", code);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string StateFrom(string authorizeUrl) =>
        QueryHelpers.ParseQuery(new Uri(authorizeUrl).Query)["state"].ToString();

    private static string SetCookieValue(DefaultHttpContext context)
    {
        var raw = context.Response.Headers.SetCookie.ToString();
        var pair = raw.Split(';')[0];
        var eq = pair.IndexOf('=');
        Assert.True(eq > 0, $"unexpected Set-Cookie: {raw}");
        Assert.Equal(DiscordOAuthService.StateCookieName, pair[..eq].Trim());
        return pair[(eq + 1)..];
    }

    // Reading RedirectHttpResult.Url avoids executing the result, which needs RequestServices
    // (a bare DefaultHttpContext has none).
    private static (int Status, string Location) RedirectOf(IResult result)
    {
        var redirect = Assert.IsType<RedirectHttpResult>(result);
        return (StatusCodes.Status302Found, redirect.Url);
    }

    private static void AssertApiError(IResult? result, int status, string code)
    {
        Assert.NotNull(result);
        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(status, statusResult.StatusCode);
        var value = Assert.IsAssignableFrom<IValueHttpResult<object>>(result);
        var body = Assert.IsType<ApiErrorBody>(value.Value);
        Assert.Equal(code, body.code);
    }
}
