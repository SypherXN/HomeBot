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

    /// <summary>
    /// How long a just-consumed token may be replayed when its replacement never reached the client
    /// (dropped connection, tab closed mid-response). A replay revokes that undelivered replacement.
    /// </summary>
    public static readonly TimeSpan ReplayGraceWindow = TimeSpan.FromSeconds(45);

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

    /// <summary>
    /// Consumes a refresh token and replaces it only if its account is still eligible. A token consumed
    /// within <see cref="ReplayGraceWindow"/> may be presented again by a request that arrived after the
    /// rotation committed (a lost response): its undelivered replacement is revoked and a new one issued.
    /// </summary>
    public (string PlainToken, DateTimeOffset ExpiresAt, string Username, string DiscordUserId)? TryConsumeAndReplace(
        string plain, out bool accountChanged)
    {
        accountChanged = false;
        if (string.IsNullOrWhiteSpace(plain))
            return null;

        var hash = HashToken(plain.Trim());

        // Captured before the write lock: a request already waiting when another request consumed this
        // token is a concurrent race, not a lost-response retry, and must not be handed a session.
        var requestStartedAt = DateTimeOffset.UtcNow;

        using var conn = _db.GetConnection();
        conn.Open();
        using var tx = conn.BeginTransaction(deferred: false);

        using var sel = conn.CreateCommand();
        sel.Transaction = tx;
        sel.CommandText = @"
            SELECT Username, DiscordUserId, ExpiresAt, ConsumedAt, ReplacementTokenHash
            FROM WebRefreshTokens WHERE TokenHash = $h";
        sel.Parameters.AddWithValue("$h", hash);
        string username, discordUserId, expRaw;
        string? consumedRaw, replacementHash;
        using (var r = sel.ExecuteReader())
        {
            if (!r.Read())
                return null;

            username = r.GetString(0).Trim();
            discordUserId = r.GetString(1).Trim();
            expRaw = r.GetString(2);
            consumedRaw = r.IsDBNull(3) ? null : r.GetString(3);
            replacementHash = r.IsDBNull(4) ? null : r.GetString(4);
        }

        var valid = DateTimeOffset.TryParse(
                expRaw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var exp) &&
            DateTimeOffset.UtcNow <= exp;

        if (consumedRaw is not null)
        {
            // Already consumed: only a lost-response replay of a recent rotation is acceptable.
            if (!valid ||
                replacementHash is null ||
                !DateTimeOffset.TryParse(
                    consumedRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var consumedAt) ||
                requestStartedAt < consumedAt ||
                DateTimeOffset.UtcNow - consumedAt > ReplayGraceWindow)
            {
                return null;
            }

            var activeUsername = TryFindActiveUsername(conn, tx, discordUserId, username, out var canonicalId);
            if (activeUsername is null)
            {
                DeleteByHash(conn, hash, tx);
                DeleteByHash(conn, replacementHash, tx);
                tx.Commit();
                accountChanged = true;
                return null;
            }

            // The replacement was never delivered, so it can be revoked; if it is gone or already used,
            // this chain was spent and replaying would mint sessions forever.
            if (DeleteUnconsumedByHash(conn, replacementHash, tx) != 1)
                return null;

            // Drop the consumed row: one lost-response retry, not an endless replay chain.
            if (DeleteByHash(conn, hash, tx) != 1)
                return null;

            var (replayed, replayedExpiresAt) = InsertForUser(conn, activeUsername, canonicalId, tx);
            tx.Commit();
            return (replayed, replayedExpiresAt, activeUsername, canonicalId);
        }

        if (!valid || username.Length == 0 || discordUserId.Length == 0)
        {
            DeleteByHash(conn, hash, tx);
            tx.Commit();
            return null;
        }

        var currentUsername = TryFindActiveUsername(conn, tx, discordUserId, username, out var currentDiscordId);
        if (currentUsername is null)
        {
            DeleteByHash(conn, hash, tx);
            tx.Commit();
            accountChanged = true;
            return null;
        }

        var (newToken, expiresAt) = InsertForUser(conn, currentUsername, currentDiscordId, tx);

        // Only the request that marks the original row consumed can have inserted a replacement.
        using (var consume = conn.CreateCommand())
        {
            consume.Transaction = tx;
            consume.CommandText = @"
                UPDATE WebRefreshTokens SET ConsumedAt = $c, ReplacementTokenHash = $r
                WHERE TokenHash = $h AND ConsumedAt IS NULL";
            // Stamp the request's own start, not the commit time: a concurrent request that began after
            // this one must fail the `requestStartedAt < consumedAt` replay test even in the same clock tick.
            consume.Parameters.AddWithValue(
                "$c", requestStartedAt.ToString("o", CultureInfo.InvariantCulture));
            consume.Parameters.AddWithValue("$r", HashToken(newToken));
            consume.Parameters.AddWithValue("$h", hash);
            if (consume.ExecuteNonQuery() != 1)
                return null;
        }

        // Consumed rows are kept only for the replay window; drop the ones that window has passed.
        DeleteStaleConsumed(conn, tx);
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
        using var tx = conn.BeginTransaction(deferred: false);

        // A rotation may already have consumed this row and held its replacement back from the client;
        // revoking only the presented hash would leave that successor usable.
        string? successor;
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT ReplacementTokenHash FROM WebRefreshTokens WHERE TokenHash = $h";
            sel.Parameters.AddWithValue("$h", hash);
            successor = sel.ExecuteScalar() as string;
        }

        DeleteByHash(conn, hash, tx);
        if (!string.IsNullOrWhiteSpace(successor))
            DeleteUnconsumedByHash(conn, successor, tx);

        tx.Commit();
    }

    /// <summary>Revokes a session without replacing it (logout).</summary>
    public void RevokePlain(string plain) => DeleteByPlain(plain);

    private static int DeleteByHash(SqliteConnection conn, string hash, SqliteTransaction? tx = null)
    {
        using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM WebRefreshTokens WHERE TokenHash = $h";
        del.Parameters.AddWithValue("$h", hash);
        return del.ExecuteNonQuery();
    }

    /// <summary>Deletes the row only while it is still unused; returns 1 for the single revoking request.</summary>
    private static int DeleteUnconsumedByHash(SqliteConnection conn, string hash, SqliteTransaction? tx = null)
    {
        using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM WebRefreshTokens WHERE TokenHash = $h AND ConsumedAt IS NULL";
        del.Parameters.AddWithValue("$h", hash);
        return del.ExecuteNonQuery();
    }

    /// <summary>Drops consumed rows whose replay window has closed, so rotation does not grow the table forever.</summary>
    private static void DeleteStaleConsumed(SqliteConnection conn, SqliteTransaction tx)
    {
        using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM WebRefreshTokens WHERE ConsumedAt IS NOT NULL AND ConsumedAt < $cutoff";
        del.Parameters.AddWithValue(
            "$cutoff",
            DateTimeOffset.UtcNow.Subtract(ReplayGraceWindow).ToString("o", CultureInfo.InvariantCulture));
        del.ExecuteNonQuery();
    }
}
