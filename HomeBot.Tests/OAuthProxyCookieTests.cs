using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

/// <summary>
/// Discord OAuth cookie handling through the real API pipeline: only the trusted loopback proxy
/// may flip the request to HTTPS, and the state cookie is bound/validated end to end.
/// </summary>
public sealed class OAuthProxyCookieTests : IDisposable
{
    private const string JwtSecret = "0123456789abcdef0123456789abcdef01234567";
    private const string RedirectUri = "https://api.homebot.test/api/auth/discord/oauth/callback";
    private const string StartPath = "/api/auth/discord/oauth/url/start";
    private const string CallbackPath = "/api/auth/discord/oauth/callback";
    private static readonly IPAddress UntrustedPeer = IPAddress.Parse("203.0.113.7");

    private readonly string? _restoreJwt;
    private readonly string? _restoreClientId;
    private readonly string? _restoreClientSecret;
    private readonly string? _restoreRedirectUri;

    public OAuthProxyCookieTests()
    {
        _restoreJwt = Environment.GetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET");
        _restoreClientId = Environment.GetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_ID");
        _restoreClientSecret = Environment.GetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_SECRET");
        _restoreRedirectUri = Environment.GetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_REDIRECT_URI");

        Environment.SetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET", JwtSecret);
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_ID", "100000000000000001");
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_SECRET", "client-secret");
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_REDIRECT_URI", RedirectUri);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOMEBOT_WEB_JWT_SECRET", _restoreJwt);
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_ID", _restoreClientId);
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_SECRET", _restoreClientSecret);
        Environment.SetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_REDIRECT_URI", _restoreRedirectUri);
    }

    [Fact]
    public async Task Forwarded_https_sets_a_secure_state_cookie_and_the_proxy_binding_still_validates()
    {
        using var host = new HomeBotIntegrationTestHost();
        var server = host.App.GetTestServer();

        Task<HttpContext> Send(IPAddress peer, string path, string query = "", string? cookie = null) =>
            server.SendAsync(http =>
            {
                http.Connection.RemoteIpAddress = peer;
                http.Request.Method = "GET";
                http.Request.Scheme = "http";
                http.Request.Path = path;
                http.Request.QueryString = new QueryString(query);
                http.Request.Headers["X-Forwarded-Proto"] = "https";
                if (cookie is not null)
                    http.Request.Headers.Cookie = cookie;
            });

        // Trusted loopback proxy: forwarded proto is honoured, so the cookie must be Secure and
        // the browser is sent to the (always-HTTPS) Discord authorize endpoint.
        var trusted = await Send(IPAddress.Loopback, StartPath);
        Assert.Equal(StatusCodes.Status302Found, trusted.Response.StatusCode);

        var setCookie = trusted.Response.Headers.SetCookie.ToString();
        Assert.Contains($"{DiscordOAuthService.StateCookieName}=", setCookie);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);

        var trustedLocation = trusted.Response.Headers.Location.ToString();
        Assert.StartsWith("https://discord.com/api/oauth2/authorize?", trustedLocation);

        var state = QueryHelpers.ParseQuery(new Uri(trustedLocation).Query)["state"].ToString();
        Assert.False(string.IsNullOrEmpty(state));
        var cookieValue = SetCookieValue(setCookie);

        // Untrusted peer: the forwarded proto is ignored, so the state cookie is not marked Secure.
        // (The Discord authorize URL itself is a fixed HTTPS endpoint, so the redirect stays HTTPS.)
        var untrusted = await Send(UntrustedPeer, StartPath);
        Assert.Equal(StatusCodes.Status302Found, untrusted.Response.StatusCode);
        var untrustedSetCookie = untrusted.Response.Headers.SetCookie.ToString();
        Assert.Contains($"{DiscordOAuthService.StateCookieName}=", untrustedSetCookie);
        Assert.DoesNotContain("secure", untrustedSetCookie, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(
            "https://discord.com/api/oauth2/authorize?",
            untrusted.Response.Headers.Location.ToString());

        // Round-trip the trusted browser binding: matching state + cookie reaches the exchange step
        // (no code yet, so it stops at missing_code — not invalid_state) and clears the cookie.
        var binding = $"{DiscordOAuthService.StateCookieName}={cookieValue}";
        var matching = await Send(
            IPAddress.Loopback, CallbackPath, $"?state={Uri.EscapeDataString(state)}&code=", binding);
        Assert.Equal(StatusCodes.Status302Found, matching.Response.StatusCode);
        var matchingLocation = matching.Response.Headers.Location.ToString();
        Assert.Contains("oauth_error=missing_code", matchingLocation);
        Assert.DoesNotContain("oauth_error=invalid_state", matchingLocation);

        var clearedCookie = matching.Response.Headers.SetCookie.ToString();
        Assert.Contains($"{DiscordOAuthService.StateCookieName}=", clearedCookie);
        Assert.Contains("max-age=0", clearedCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", clearedCookie, StringComparison.OrdinalIgnoreCase);

        // A genuinely valid state is still rejected when the binding cookie is absent…
        var missingCookie = await Send(
            IPAddress.Loopback, CallbackPath, $"?state={Uri.EscapeDataString(state)}&code=whatever");
        Assert.Equal(StatusCodes.Status302Found, missingCookie.Response.StatusCode);
        Assert.Contains(
            "oauth_error=invalid_state",
            missingCookie.Response.Headers.Location.ToString());

        // …or when the cookie does not match the state.
        var tamperedCookie = await Send(
            IPAddress.Loopback, CallbackPath,
            $"?state={Uri.EscapeDataString(state)}&code=whatever",
            $"{DiscordOAuthService.StateCookieName}=deadbeef");
        Assert.Equal(StatusCodes.Status302Found, tamperedCookie.Response.StatusCode);
        Assert.Contains(
            "oauth_error=invalid_state",
            tamperedCookie.Response.Headers.Location.ToString());

        // A tampered state is rejected before any exchange, even with the real cookie.
        var tamperedState = await Send(
            IPAddress.Loopback, CallbackPath, "?state=tampered-state&code=whatever", binding);
        Assert.Equal(StatusCodes.Status302Found, tamperedState.Response.StatusCode);
        Assert.Contains(
            "oauth_error=invalid_state",
            tamperedState.Response.Headers.Location.ToString());
    }

    [Fact]
    public async Task Production_pipeline_applies_forwarded_https_before_https_redirection()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"homebot_prod_oauth_{Guid.NewGuid():N}.db");
        try
        {
            var sc = new ServiceCollection();
            sc.AddHomeBotApiTestServices(dbPath);
            using var services = sc.BuildServiceProvider();
            services.GetRequiredService<ConfigService>().Set("timezone", "UTC");

            var builder = WebApplication.CreateBuilder(
                new WebApplicationOptions { EnvironmentName = "Production" });
            builder.WebHost.UseTestServer();
            // TestServer has no https listener; pin the port so UseHttpsRedirection can act.
            builder.Services.Configure<HttpsRedirectionOptions>(o => o.HttpsPort = 443);
            HomeBotApiHost.AddApiCors(builder);
            builder.AddPhase3Services(
                mutationPermitsPerMinute: 100_000,
                authLoginPerMinute: 100_000,
                oauthConsumePerMinute: 100_000,
                oauthBrowserPerMinute: 100_000,
                authAccountWritePerMinute: 100_000,
                discordStatusPollPerMinute: 100_000,
                authRefreshPerMinute: 100_000);
            await using var app = builder.Build();
            HomeBotApiHost.Configure(app, services, HomeBotIntegrationTestHost.DefaultToken);
            app.MapGet("/probe", (HttpRequest http) => Results.Ok(new { scheme = http.Scheme }));
            await app.StartAsync();

            Task<HttpContext> Send(bool forwardedProto) => app.GetTestServer().SendAsync(http =>
            {
                http.Connection.RemoteIpAddress = IPAddress.Loopback;
                http.Request.Method = "GET";
                http.Request.Scheme = "http";
                http.Request.Path = "/probe";
                if (forwardedProto)
                    http.Request.Headers["X-Forwarded-Proto"] = "https";
            });

            // Forwarded headers runs before HttpsRedirection: the proxy-terminated request is
            // already "https" by the time redirection looks at it, so it is not bounced.
            var forwarded = await Send(forwardedProto: true);
            Assert.Equal(StatusCodes.Status200OK, forwarded.Response.StatusCode);

            // Without the trusted header the request stays http and HttpsRedirection kicks in.
            // (HSTS is skipped here because the default host is loopback, which HSTS excludes.)
            var plain = await Send(forwardedProto: false);
            Assert.Equal(StatusCodes.Status307TemporaryRedirect, plain.Response.StatusCode);
            Assert.StartsWith("https://", plain.Response.Headers.Location.ToString());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (File.Exists(dbPath))
                    File.Delete(dbPath);
            }
            catch
            {
                // ignore file lock races on Windows
            }
        }
    }

    private static string SetCookieValue(string raw)
    {
        var pair = raw.Split(';')[0];
        var eq = pair.IndexOf('=');
        Assert.True(eq > 0, $"unexpected Set-Cookie: {raw}");
        return pair[(eq + 1)..];
    }
}
