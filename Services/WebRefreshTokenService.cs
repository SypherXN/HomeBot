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

    /// <summary>
    /// Short grace window allowing an in-flight logout with a just-rotated refresh token
    /// to still revoke the account's current generation (never past the token's original expiry).
    /// </summary>
    internal static readonly TimeSpan RotatedLogoutGraceWindow = TimeSpan.FromMinutes(2);

    public static string HashToken(string plain) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plain)));

    /// <summary>Inserts a new refresh row and returns the plaintext token (show once to the client).</summary>
    public (string PlainToken, DateTimeOffset ExpiresAt) IssueForUser(string username, string discordUserId) =>
        IssueForUser(username, discordUserId, null);

    internal (string PlainToken, DateTimeOffset ExpiresAt) IssueForUser(
        string username, string discordUserId, string? tokenStamp)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        return InsertForUser(conn, username, discordUserId, tokenStamp);
    }

    private static (string PlainToken, DateTimeOffset ExpiresAt) InsertForUser(
        SqliteConnection conn, string username, string discordUserId, string? tokenStamp, SqliteTransaction? tx = null)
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
        cmd.CommandText = $@"
            INSERT INTO WebRefreshTokens (TokenHash, Username, DiscordUserId, ExpiresAt, CreatedAt, TokenStamp)
            VALUES ($h, $u, $d, $e, $c, COALESCE($stamp, (
                SELECT {WebAuthService.TokenStampSql} FROM WebUsers
                WHERE ltrim(trim(DiscordUserId), '0') = ltrim($d, '0') AND IsActive = 1)))";
        cmd.Parameters.AddWithValue("$h", hash);
        cmd.Parameters.AddWithValue("$u", username.Trim());
        cmd.Parameters.AddWithValue("$d", discordUserId.Trim());
        cmd.Parameters.AddWithValue("$e", expStr);
        cmd.Parameters.AddWithValue("$c", created);
        cmd.Parameters.AddWithValue("$stamp", (object?)tokenStamp ?? DBNull.Value);
        cmd.ExecuteNonQuery();

        return (plain, exp);
    }

    /// <summary>Consumes a refresh token once and replaces it only if its account is still eligible.</summary>
    public (string PlainToken, DateTimeOffset ExpiresAt, string Username, string DiscordUserId)? TryConsumeAndReplace(
        string plain, out bool accountChanged) => TryConsumeAndReplace(plain, out accountChanged, out _);

    internal (string PlainToken, DateTimeOffset ExpiresAt, string Username, string DiscordUserId)? TryConsumeAndReplace(
        string plain, out bool accountChanged, out string tokenStamp) =>
        Consume(plain, revoke: false, out accountChanged, out tokenStamp);

    private (string PlainToken, DateTimeOffset ExpiresAt, string Username, string DiscordUserId)? Consume(
        string plain, bool revoke, out bool accountChanged, out string tokenStamp)
    {
        accountChanged = false;
        tokenStamp = "";
        if (string.IsNullOrWhiteSpace(plain))
            return null;

        var hash = HashToken(plain.Trim());

        using var conn = _db.GetConnection();
        conn.Open();
        using var tx = conn.BeginTransaction(deferred: false);

        using var sel = conn.CreateCommand();
        sel.Transaction = tx;
        // Refresh only consumes live rows; logout also honors recent rotation tombstones within RotatedLogoutGraceWindow.
        sel.CommandText = revoke
            ? @"
                SELECT Username, DiscordUserId, ExpiresAt, TokenStamp, ConsumedAt
                FROM WebRefreshTokens WHERE TokenHash = $h"
            : @"
                SELECT Username, DiscordUserId, ExpiresAt, TokenStamp, ConsumedAt
                FROM WebRefreshTokens WHERE TokenHash = $h AND ConsumedAt IS NULL";
        sel.Parameters.AddWithValue("$h", hash);
        string username, discordUserId, expRaw;
        string? consumedRaw;
        using (var r = sel.ExecuteReader())
        {
            if (!r.Read())
                return null;

            username = r.GetString(0).Trim();
            discordUserId = r.GetString(1).Trim();
            expRaw = r.GetString(2);
            tokenStamp = r.IsDBNull(3) ? "" : r.GetString(3);
            consumedRaw = r.IsDBNull(4) ? null : r.GetString(4);
        }

        var now = DateTimeOffset.UtcNow;
        var valid = DateTimeOffset.TryParse(
                expRaw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var exp) &&
            now <= exp;

        if (!valid || username.Length == 0 || discordUserId.Length == 0 ||
            (revoke && consumedRaw is not null && !IsWithinLogoutGrace(consumedRaw, exp, now)))
        {
            if (DeleteRowByHash(conn, hash, liveOnly: !revoke, tx) == 1)
                tx.Commit();
            return null;
        }

        var currentUsername = TryFindActiveUsername(conn, tx, discordUserId, username, tokenStamp, out var currentDiscordId);
        if (currentUsername is null)
        {
            if (DeleteRowByHash(conn, hash, liveOnly: !revoke, tx) != 1)
                return null;
            tx.Commit();
            accountChanged = true;
            return null;
        }

        if (revoke)
        {
            if (DeleteRowByHash(conn, hash, liveOnly: false, tx) != 1)
                return null;

            // The same write transaction consumes the valid refresh token (or recent rotation tombstone)
            // and revokes its current account generation.
            using var bump = conn.CreateCommand();
            bump.Transaction = tx;
            bump.CommandText = "UPDATE WebUsers SET TokenVersion = TokenVersion + 1 WHERE Username = $u COLLATE NOCASE";
            bump.Parameters.AddWithValue("$u", currentUsername);
            bump.ExecuteNonQuery();
            tx.Commit();
            return null;
        }

        // Only the request that marks the presented live row consumed may insert a replacement.
        if (MarkConsumedByHash(conn, hash, now, tx) != 1)
            return null;

        var (newToken, expiresAt) = InsertForUser(conn, currentUsername, currentDiscordId, tokenStamp, tx);
        PruneAgedTombstones(conn, tx, now);

        tx.Commit();
        return (newToken, expiresAt, currentUsername, currentDiscordId);
    }

    /// <summary>
    /// Returns the still-active account for the row's Discord id when it still owns <paramref name="username"/>.
    /// </summary>
    private static string? TryFindActiveUsername(
        SqliteConnection conn, SqliteTransaction tx, string discordUserId, string username, string tokenStamp,
        out string canonicalId)
    {
        canonicalId = "";
        if (!ulong.TryParse(discordUserId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id == 0)
            return null;

        canonicalId = id.ToString(CultureInfo.InvariantCulture);
        using var user = conn.CreateCommand();
        user.Transaction = tx;
        user.CommandText = $@"
            SELECT Username FROM WebUsers
            WHERE ltrim(trim(DiscordUserId), '0') = $d AND IsActive = 1
              AND {WebAuthService.TokenStampSql} = $stamp";
        user.Parameters.AddWithValue("$d", canonicalId);
        user.Parameters.AddWithValue("$stamp", tokenStamp);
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
        DeleteRowByHash(conn, hash, liveOnly: true);
    }

    /// <summary>Revokes the account's current web sessions when presented with a valid refresh token.</summary>
    public void RevokePlain(string plain) => _ = Consume(plain, revoke: true, out _, out _);

    private static bool IsWithinLogoutGrace(string? consumedRaw, DateTimeOffset exp, DateTimeOffset now) =>
        DateTimeOffset.TryParse(
            consumedRaw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var consumedAt) &&
        now <= exp &&
        consumedAt <= now &&
        now - consumedAt <= RotatedLogoutGraceWindow;

    private static int MarkConsumedByHash(
        SqliteConnection conn, string hash, DateTimeOffset consumedAt, SqliteTransaction tx)
    {
        using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE WebRefreshTokens SET ConsumedAt = $c WHERE TokenHash = $h AND ConsumedAt IS NULL";
        upd.Parameters.AddWithValue("$c", consumedAt.ToString("o", CultureInfo.InvariantCulture));
        upd.Parameters.AddWithValue("$h", hash);
        return upd.ExecuteNonQuery();
    }

    private static void PruneAgedTombstones(SqliteConnection conn, SqliteTransaction tx, DateTimeOffset now)
    {
        List<long>? expiredIds = null;
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT Id, ConsumedAt, ExpiresAt FROM WebRefreshTokens WHERE ConsumedAt IS NOT NULL";
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                var consumedRaw = r.IsDBNull(1) ? null : r.GetString(1);
                var expRaw = r.IsDBNull(2) ? null : r.GetString(2);
                var validExp = DateTimeOffset.TryParse(
                    expRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var exp);
                if (!validExp || !IsWithinLogoutGrace(consumedRaw, exp, now))
                    (expiredIds ??= new List<long>()).Add(r.GetInt64(0));
            }
        }

        if (expiredIds is null)
            return;

        using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM WebRefreshTokens WHERE Id = $id";
        var idParam = del.Parameters.Add("$id", SqliteType.Integer);
        foreach (var id in expiredIds)
        {
            idParam.Value = id;
            del.ExecuteNonQuery();
        }
    }

    private static int DeleteRowByHash(
        SqliteConnection conn, string hash, bool liveOnly, SqliteTransaction? tx = null)
    {
        using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = liveOnly
            ? "DELETE FROM WebRefreshTokens WHERE TokenHash = $h AND ConsumedAt IS NULL"
            : "DELETE FROM WebRefreshTokens WHERE TokenHash = $h";
        del.Parameters.AddWithValue("$h", hash);
        return del.ExecuteNonQuery();
    }
}
