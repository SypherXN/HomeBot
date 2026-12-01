using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;

/// <summary>
/// Opaque browser refresh tokens (hashed at rest) for rotating web sessions alongside short-lived JWTs.
/// </summary>
public sealed class WebRefreshTokenService
{
    private readonly DatabaseService _db;

    public WebRefreshTokenService(DatabaseService db) => _db = db;

    /// <summary>Default 30 days; override with <c>HOMEBOT_WEB_REFRESH_TTL_SECONDS</c> (3600–31536000).</summary>
    public static int RefreshTokenLifetimeSeconds
    {
        get
        {
            var raw = Environment.GetEnvironmentVariable("HOMEBOT_WEB_REFRESH_TTL_SECONDS");
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) &&
                n >= 3600 &&
                n <= 86400 * 365)
            {
                return n;
            }

            return 60 * 60 * 24 * 30;
        }
    }

    public static string HashToken(string plain) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plain)));

    /// <summary>Inserts a new refresh row and returns the plaintext token (show once to the client).</summary>
    public (string PlainToken, DateTimeOffset ExpiresAt) IssueForUser(string username, string discordUserId)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        return InsertForUser(conn, username, discordUserId);
    }

    private static (string PlainToken, DateTimeOffset ExpiresAt) InsertForUser(
        SqliteConnection conn, string username, string discordUserId, SqliteTransaction? tx = null)
    {
        var buf = new byte[32];
        RandomNumberGenerator.Fill(buf);
        var plain = WebEncoders.Base64UrlEncode(buf);
        var hash = HashToken(plain);
        var exp = DateTimeOffset.UtcNow.AddSeconds(RefreshTokenLifetimeSeconds);
        var expStr = exp.ToString("o", CultureInfo.InvariantCulture);
        var created = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO WebRefreshTokens (TokenHash, Username, DiscordUserId, ExpiresAt, CreatedAt)
            VALUES ($h, $u, $d, $e, $c)";
        cmd.Parameters.AddWithValue("$h", hash);
        cmd.Parameters.AddWithValue("$u", username.Trim());
        cmd.Parameters.AddWithValue("$d", discordUserId.Trim());
        cmd.Parameters.AddWithValue("$e", expStr);
        cmd.Parameters.AddWithValue("$c", created);
        cmd.ExecuteNonQuery();

        return (plain, exp);
    }

    /// <summary>Consumes a refresh token once and replaces it only if its account is still eligible.</summary>
    public (string PlainToken, DateTimeOffset ExpiresAt, string Username, string DiscordUserId)? TryConsumeAndReplace(
        string plain, out bool accountChanged)
    {
        accountChanged = false;
        if (string.IsNullOrWhiteSpace(plain))
            return null;

        var hash = HashToken(plain.Trim());

        using var conn = _db.GetConnection();
        conn.Open();
        using var tx = conn.BeginTransaction(deferred: false);

        using var sel = conn.CreateCommand();
        sel.Transaction = tx;
        // ConsumedAt only guards legacy tombstones; ReplacementTokenHash is no longer used.
        sel.CommandText = @"
            SELECT Username, DiscordUserId, ExpiresAt
            FROM WebRefreshTokens WHERE TokenHash = $h AND ConsumedAt IS NULL";
        sel.Parameters.AddWithValue("$h", hash);
        string username, discordUserId, expRaw;
        using (var r = sel.ExecuteReader())
        {
            if (!r.Read())
                return null;

            username = r.GetString(0).Trim();
            discordUserId = r.GetString(1).Trim();
            expRaw = r.GetString(2);
        }

        var valid = DateTimeOffset.TryParse(
                expRaw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var exp) &&
            DateTimeOffset.UtcNow <= exp;

        // Only the request that deletes the presented row may insert a replacement.
        if (DeleteByHash(conn, hash, tx) != 1)
            return null;

        if (!valid || username.Length == 0 || discordUserId.Length == 0)
        {
            tx.Commit();
            return null;
        }

        var currentUsername = TryFindActiveUsername(conn, tx, discordUserId, username, out var currentDiscordId);
        if (currentUsername is null)
        {
            tx.Commit();
            accountChanged = true;
            return null;
        }

        var (newToken, expiresAt) = InsertForUser(conn, currentUsername, currentDiscordId, tx);

        tx.Commit();
        return (newToken, expiresAt, currentUsername, currentDiscordId);
    }

    /// <summary>
    /// Returns the still-active account for the row's Discord id when it still owns <paramref name="username"/>.
    /// </summary>
    private static string? TryFindActiveUsername(
        SqliteConnection conn, SqliteTransaction tx, string discordUserId, string username, out string canonicalId)
    {
        canonicalId = "";
        if (!ulong.TryParse(discordUserId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id == 0)
            return null;

        canonicalId = id.ToString(CultureInfo.InvariantCulture);
        using var user = conn.CreateCommand();
        user.Transaction = tx;
        user.CommandText = @"
            SELECT Username FROM WebUsers
            WHERE ltrim(trim(DiscordUserId), '0') = $d AND IsActive = 1";
        user.Parameters.AddWithValue("$d", canonicalId);
        var activeUsername = (user.ExecuteScalar() as string)?.Trim();
        return activeUsername is not null &&
            string.Equals(activeUsername, username, StringComparison.OrdinalIgnoreCase)
            ? activeUsername
            : null;
    }

    /// <summary>Deletes the refresh row for this plaintext token, if any (after issuing a new session).</summary>
    public void DeleteByPlain(string plain)
    {
        if (string.IsNullOrWhiteSpace(plain))
            return;
        var hash = HashToken(plain.Trim());
        using var conn = _db.GetConnection();
        conn.Open();
        DeleteByHash(conn, hash);
    }

    /// <summary>Revokes a session without replacing it (logout).</summary>
    public void RevokePlain(string plain) => DeleteByPlain(plain);

    private static int DeleteByHash(SqliteConnection conn, string hash, SqliteTransaction? tx = null)
    {
        using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM WebRefreshTokens WHERE TokenHash = $h AND ConsumedAt IS NULL";
        del.Parameters.AddWithValue("$h", hash);
        return del.ExecuteNonQuery();
    }
}
