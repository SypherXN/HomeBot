using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

/// <summary>
/// Discord OAuth2 (authorization code) for Web UI sign-in. Uses env
/// <c>HOMEBOT_DISCORD_OAUTH_CLIENT_ID</c>, <c>HOMEBOT_DISCORD_OAUTH_CLIENT_SECRET</c>,
/// <c>HOMEBOT_DISCORD_OAUTH_REDIRECT_URI</c> (must match the Discord app redirect URL exactly),
/// and <c>HOMEBOT_WEB_OAUTH_FRONTEND_URL</c> for the browser return path.
/// </summary>
public sealed class DiscordOAuthService
{
    private const string DiscordTokenEndpoint = "https://discord.com/api/oauth2/token";
    private const string DiscordMeEndpoint = "https://discord.com/api/users/@me";
    private const string DiscordAuthorizeHost = "https://discord.com/api/oauth2/authorize";
    private const string StateCookiePath = "/api/auth/discord/oauth";
    private const string CallbackPathSuffix = "/api/auth/discord/oauth/callback";
    private const string StartPath = "/api/auth/discord/oauth/url/start";
    private static readonly TimeSpan StateCookieLifetime = TimeSpan.FromMinutes(10);

    /// <summary>Cookie carrying the browser binding for a pending OAuth <c>state</c>.</summary>
    public const string StateCookieName = "homebot_discord_oauth_state";

    private readonly DatabaseService _db;
    private readonly WebAuthService _auth;
    private readonly WebRefreshTokenService _refreshTokens;

    public DiscordOAuthService(DatabaseService db, WebAuthService auth, WebRefreshTokenService refreshTokens)
    {
        _db = db;
        _auth = auth;
        _refreshTokens = refreshTokens;
    }

    public static string? ReadClientId() => Environment.GetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_ID")?.Trim();

    public static string? ReadClientSecret() =>
        Environment.GetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_CLIENT_SECRET")?.Trim();

    public static string? ReadRedirectUri() =>
        Environment.GetEnvironmentVariable("HOMEBOT_DISCORD_OAUTH_REDIRECT_URI")?.Trim();

    public static string ReadFrontendBase() =>
        Environment.GetEnvironmentVariable("HOMEBOT_WEB_OAUTH_FRONTEND_URL")?.Trim() ?? "http://localhost:5173";

    public bool IsOAuthConfigured() =>
        !string.IsNullOrEmpty(ReadClientId()) &&
        !string.IsNullOrEmpty(ReadClientSecret()) &&
        !string.IsNullOrEmpty(ReadRedirectUri());

    /// <summary>
    /// Validates the configuration needed to start a flow; returns <c>null</c> when the flow may start.
    /// </summary>
    public IResult? ValidateStartConfiguration() => TryValidateAuthorizeConfig(out _);

    /// <summary>
    /// URL the browser must navigate to in order to start a flow: a top-level navigation to
    /// <c>/api/auth/discord/oauth/url/start</c>, which sets the state-binding cookie and redirects to Discord.
    /// </summary>
    public static string BuildStartUrl()
    {
        var redirect = (ReadRedirectUri() ?? "").Trim().TrimEnd('/');
        string baseUrl;
        if (redirect.EndsWith(CallbackPathSuffix, StringComparison.OrdinalIgnoreCase))
            baseUrl = redirect[..^CallbackPathSuffix.Length];
        else if (Uri.TryCreate(redirect, UriKind.Absolute, out var uri))
            baseUrl = uri.GetLeftPart(UriPartial.Authority);
        else
            baseUrl = redirect;
        return baseUrl + StartPath;
    }

    /// <summary>
    /// Mints a signed state, binds it to this browser with a short-lived cookie, and returns the
    /// Discord authorize URL. Must be called from a top-level navigation so the cookie is stored.
    /// </summary>
    public IResult? TryStartAuthorize(HttpRequest request, out string authorizeUrl)
    {
        authorizeUrl = "";
        var err = TryValidateAuthorizeConfig(out var secret);
        if (err != null)
            return err;

        var state = CreateSignedState(secret!);
        SetStateCookie(request, state, secret!);
        authorizeUrl = BuildAuthorizeUrl(state);
        return null;
    }

    private IResult? TryValidateAuthorizeConfig(out string? secret)
    {
        secret = null;
        if (!IsOAuthConfigured())
        {
            return ApiResults.BadRequest(
                "Discord OAuth is not configured (set HOMEBOT_DISCORD_OAUTH_CLIENT_ID, HOMEBOT_DISCORD_OAUTH_CLIENT_SECRET, HOMEBOT_DISCORD_OAUTH_REDIRECT_URI).",
                "oauth_not_configured");
        }

        secret = WebAuthService.ReadJwtSecret();
        if (!WebAuthService.IsJwtSecretConfigured(secret))
        {
            return ApiResults.BadRequest(
                "HOMEBOT_WEB_JWT_SECRET (min 32 UTF-8 bytes) is required for web sign-in.",
                "jwt_not_configured");
        }

        return null;
    }

    private static string BuildAuthorizeUrl(string state)
    {
        var q = new Dictionary<string, string?>
        {
            ["client_id"] = ReadClientId()!,
            ["redirect_uri"] = ReadRedirectUri()!,
            ["response_type"] = "code",
            ["scope"] = "identify",
            ["state"] = state,
            ["prompt"] = "consent",
        };
        return QueryHelpers.AddQueryString(DiscordAuthorizeHost, q);
    }

    public async Task<IResult> HandleCallbackAsync(
        HttpRequest request, string code, string state, CancellationToken cancellationToken)
    {
        var fe = ReadFrontendBase().TrimEnd('/');
        var secret = WebAuthService.ReadJwtSecret();
        var cookie = request.Cookies[StateCookieName];
        var boundSecret = secret is not null && WebAuthService.IsJwtSecretConfigured(secret);

        var stateOk =
            boundSecret &&
            cookie is not null &&
            ValidateSignedState(state, secret!) &&
            FixedTimeEquals(cookie, StateCookieValue(state, secret!));

        // One-shot: drop the binding cookie whenever the browser presents one.
        if (cookie is not null)
            ClearStateCookie(request);

        if (!stateOk)
            return Results.Redirect($"{fe}/oauth/callback?oauth_error=invalid_state");

        if (string.IsNullOrWhiteSpace(code))
            return Results.Redirect($"{fe}/oauth/callback?oauth_error=missing_code");

        string discordId;
        try
        {
            discordId = await ExchangeCodeAndGetUserIdAsync(code, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return Results.Redirect($"{fe}/oauth/callback?oauth_error=token_exchange_failed");
        }

        return CompleteCallback(discordId, fe);
    }

    internal IResult CompleteCallback(string discordId, string fe)
    {
        var login = _auth.TryIssueJwtForWebUserByDiscordId(discordId, out var tokenStamp, markDiscordVerified: true);
        if (login is null)
        {
            return Results.Redirect(
                $"{fe}/oauth/callback?oauth_error=no_web_account&message=" +
                Uri.EscapeDataString(
                    "No web user is linked to this Discord account. Create one on the setup page first, then try again."));
        }

        var (_, username, did) = login.Value;
        var exchange = CreateExchangeCode();
        StoreExchange(exchange, username, did, tokenStamp);

        return Results.Redirect($"{fe}/oauth/callback?oauth_code={Uri.EscapeDataString(exchange)}");
    }

    public IResult? TryConsumeExchange(string code, out DiscordOAuthConsumeResult? tokens)
    {
        tokens = null;
        if (string.IsNullOrWhiteSpace(code))
            return ApiResults.Validation("code is required.");

        string username;
        string discordUserId;
        string? expectedTokenStamp;

        using (var conn = _db.GetConnection())
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            // One statement: the row is deleted by the same statement that returns it, so exactly one
            // caller can receive it (SQLite serializes writers; the loser gets no row).
            cmd.CommandText = @"
                DELETE FROM WebOAuthExchangeCodes WHERE Code = $c
                RETURNING Username, DiscordUserId, ExpiresAt, TokenStamp";
            cmd.Parameters.AddWithValue("$c", code.Trim());

            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return ApiResults.BadRequest("Unknown or expired OAuth code.", "oauth_code_invalid");

            username = reader.GetString(0);
            discordUserId = reader.GetString(1);
            var expRaw = reader.GetString(2);
            expectedTokenStamp = reader.IsDBNull(3) ? null : reader.GetString(3);
            reader.Close();

            // The row was already removed by the DELETE above.
            if (!DateTimeOffset.TryParse(
                    expRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var exp) || DateTimeOffset.UtcNow > exp)
            {
                return ApiResults.BadRequest("OAuth code has expired.", "oauth_code_expired");
            }
        }

        if (string.IsNullOrEmpty(expectedTokenStamp) ||
            _auth.TryIssueJwtForWebUserByDiscordId(
                discordUserId, out var tokenStamp, expectedTokenStamp: expectedTokenStamp) is not { } fresh ||
            !string.Equals(fresh.Username, username, StringComparison.OrdinalIgnoreCase))
            return ApiResults.BadRequest("Account no longer exists or has changed.", "oauth_account_invalid");

        var (rPlain, rExp) = _refreshTokens.IssueForUser(username, discordUserId, tokenStamp);
        var refreshSec = (int)Math.Clamp((rExp - DateTimeOffset.UtcNow).TotalSeconds, 1, int.MaxValue);
        tokens = new DiscordOAuthConsumeResult(
            fresh.AccessToken,
            username,
            discordUserId,
            rPlain,
            refreshSec);
        return null;
    }

    public sealed record DiscordOAuthConsumeResult(
        string AccessToken,
        string Username,
        string DiscordUserId,
        string RefreshToken,
        int RefreshExpiresInSeconds);

    private static string StateCookieValue(string state, string jwtSecret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(jwtSecret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes("discord-oauth-state:" + state)));
    }

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(a),
            Encoding.UTF8.GetBytes(b));

    private static CookieOptions StateCookieOptions(bool secure, TimeSpan maxAge) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = secure,
        Path = StateCookiePath,
        MaxAge = maxAge,
        IsEssential = true,
    };

    private static void SetStateCookie(HttpRequest request, string state, string jwtSecret) =>
        request.HttpContext.Response.Cookies.Append(
            StateCookieName,
            StateCookieValue(state, jwtSecret),
            StateCookieOptions(request.IsHttps, StateCookieLifetime));

    private static void ClearStateCookie(HttpRequest request) =>
        request.HttpContext.Response.Cookies.Append(
            StateCookieName,
            "",
            StateCookieOptions(request.IsHttps, TimeSpan.Zero));

    private void StoreExchange(string code, string username, string discordUserId, string tokenStamp)
    {
        var exp = DateTimeOffset.UtcNow.AddMinutes(2).ToString("o", CultureInfo.InvariantCulture);
        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO WebOAuthExchangeCodes (Code, Username, DiscordUserId, ExpiresAt, TokenStamp)
            VALUES ($c, $u, $d, $e, $stamp)";
        cmd.Parameters.AddWithValue("$c", code);
        cmd.Parameters.AddWithValue("$u", username);
        cmd.Parameters.AddWithValue("$d", discordUserId);
        cmd.Parameters.AddWithValue("$e", exp);
        cmd.Parameters.AddWithValue("$stamp", tokenStamp);
        cmd.ExecuteNonQuery();
    }

    private static string CreateExchangeCode() => Guid.NewGuid().ToString("N");

    private async Task<string> ExchangeCodeAndGetUserIdAsync(string code, CancellationToken cancellationToken)
    {
        using var http = new HttpClient();

        var clientId = ReadClientId()!;
        var clientSecret = ReadClientSecret()!;
        var redirect = ReadRedirectUri()!;

        var body = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirect,
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, DiscordTokenEndpoint);
        req.Content = new FormUrlEncodedContent(body);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var txt = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Discord token: {resp.StatusCode} {txt}");

        using var tokenDoc = JsonDocument.Parse(txt);
        var access = tokenDoc.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Missing access_token");

        using var meReq = new HttpRequestMessage(HttpMethod.Get, DiscordMeEndpoint);
        meReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var meResp = await http.SendAsync(meReq, cancellationToken).ConfigureAwait(false);
        var meTxt = await meResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!meResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Discord @me: {meResp.StatusCode} {meTxt}");

        using var meDoc = JsonDocument.Parse(meTxt);
        var id = meDoc.RootElement.GetProperty("id").GetString();
        if (string.IsNullOrWhiteSpace(id) ||
            !ulong.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) ||
            uid == 0)
        {
            throw new InvalidOperationException("Invalid user id from Discord.");
        }

        return id;
    }

    private static string CreateSignedState(string jwtSecret)
    {
        var exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        var rnd = Guid.NewGuid().ToString("N");
        var payload = $"{exp}.{rnd}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(jwtSecret));
        var sig = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
        var combined = $"{payload}.{sig}";
        return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(combined));
    }

    private static bool ValidateSignedState(string state, string jwtSecret)
    {
        try
        {
            var bytes = WebEncoders.Base64UrlDecode(state);
            var combined = Encoding.UTF8.GetString(bytes);
            var lastDot = combined.LastIndexOf('.');
            if (lastDot <= 0)
                return false;
            var payload = combined[..lastDot];
            var sigHex = combined[(lastDot + 1)..];
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(jwtSecret));
            var expected = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
            if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(expected),
                    Convert.FromHexString(sigHex)))
                return false;

            var expSep = payload.IndexOf('.');
            if (expSep <= 0)
                return false;
            if (!long.TryParse(payload[..expSep], NumberStyles.Integer, CultureInfo.InvariantCulture, out var expUnix))
                return false;

            var exp = DateTimeOffset.FromUnixTimeSeconds(expUnix);
            return DateTimeOffset.UtcNow <= exp;
        }
        catch
        {
            return false;
        }
    }
}
