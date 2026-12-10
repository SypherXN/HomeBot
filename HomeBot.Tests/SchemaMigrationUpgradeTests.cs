using Microsoft.Data.Sqlite;
using Xunit;

namespace HomeBot.Tests;

/// <summary>
/// A database created by the deployed (pre-upgrade) schema must keep every row when the newer
/// additive migrations apply, and re-running them must be a no-op. The upgraded file is also
/// compared against a fresh database so migrated tables cannot silently drift.
/// </summary>
public sealed class SchemaMigrationUpgradeTests : IDisposable
{
    /// <summary>The first migration in <see cref="DatabaseSchemaMigrations.All"/> that ships after the deployed schema.</summary>
    private const string FirstNewMigration = "017_budget_transaction_indexes";

    private readonly string _dbPath;
    private readonly string _freshPath;

    public SchemaMigrationUpgradeTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_migrate_{Guid.NewGuid():N}.db");
        _freshPath = Path.Combine(Path.GetTempPath(), $"homebot_migrate_fresh_{Guid.NewGuid():N}.db");
        DeleteIfExists(_dbPath);
        DeleteIfExists(_freshPath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        DeleteIfExists(_dbPath);
        DeleteIfExists(_freshPath);
    }

    [Fact]
    public void Populated_database_upgrades_without_losing_rows_and_reapply_is_a_noop()
    {
        var firstNewIndex = IndexOf(FirstNewMigration);
        Assert.True(DatabaseSchemaMigrations.All.Count > firstNewIndex);
        Assert.Contains("017_budget_transaction_indexes", DatabaseSchemaMigrations.All.Select(m => m.Id));
        Assert.Contains("018_web_session_generation", DatabaseSchemaMigrations.All.Select(m => m.Id));
        Assert.Contains("019_web_oauth_exchange_stamp", DatabaseSchemaMigrations.All.Select(m => m.Id));

        int accountId;
        int transferAccountId;
        int transactionId;
        int transferId;
        int tagId;
        string accountNumber;
        string transferNumber;

        // 1) Build the deployed schema (everything before the first new migration) and seed rows.
        using (var conn = Open(_dbPath))
        {
            CreatePreUpgradeBaseTables(conn);
            SchemaMigrationRunner.Run(conn, DatabaseSchemaMigrations.All.Take(firstNewIndex).ToList());

            Execute(conn, @"
                INSERT INTO BudgetAccounts (Name, AccountType, Currency, CurrentBalance, IsActive)
                VALUES ('Brokerage', 'investment', 'USD', 12500.5, 1)");
            accountId = (int)LastRowId(conn);

            Execute(conn, @"
                INSERT INTO BudgetAccounts (Name, AccountType, Currency, CurrentBalance, IsActive)
                VALUES ('Savings', 'savings', 'USD', 4000, 1)");
            transferAccountId = (int)LastRowId(conn);

            Execute(conn, $@"
                INSERT INTO BudgetTransactions
                    (Type, Amount, AmountInput, AccountId, Note, TransactionDate, Currency, ExchangeRateToHome)
                VALUES ('expense', 25.5, '25.50', {accountId}, 'Coffee', '2026-01-15', 'USD', 1)");
            transactionId = (int)LastRowId(conn);

            // Transfer row exercises the 017 TransferToAccountId index and the 014 column.
            Execute(conn, $@"
                INSERT INTO BudgetTransactions
                    (Type, Amount, AmountInput, AccountId, TransferToAccountId, TransferToAmount,
                     Note, TransactionDate, Currency, ExchangeRateToHome)
                VALUES ('transfer', 50, '50.00', {accountId}, {transferAccountId}, 50,
                        'Move to savings', '2026-01-20', 'USD', 1)");
            transferId = (int)LastRowId(conn);

            Execute(conn, $@"
                INSERT INTO BudgetTransactionSplits (TransactionId, Amount)
                VALUES ({transactionId}, 25.5)");
            Execute(conn, "INSERT INTO BudgetTags (Name) VALUES ('work')");
            tagId = (int)LastRowId(conn);
            Execute(conn, $@"
                INSERT INTO BudgetTransactionTags (TransactionId, TagId)
                VALUES ({transactionId}, {tagId})");

            Execute(conn, @"
                INSERT INTO WebUsers (Username, PasswordHash, DiscordUserId)
                VALUES ('alice', 'hash', '100001')");
            Execute(conn, @"
                INSERT INTO WebRefreshTokens (TokenHash, Username, DiscordUserId, ExpiresAt, CreatedAt)
                VALUES ('refresh-hash', 'alice', '100001', '2030-01-01T00:00:00Z', '2026-01-01T00:00:00Z')");
            Execute(conn, @"
                INSERT INTO WebOAuthExchangeCodes (Code, Username, DiscordUserId, ExpiresAt)
                VALUES ('pending-code', 'alice', '100001', '2030-01-01T00:00:00Z')");

            accountNumber = Text(conn, $"SELECT Name FROM BudgetAccounts WHERE Id = {accountId}");
            transferNumber = Text(conn, $"SELECT Note FROM BudgetTransactions WHERE Id = {transferId}");
        }

        // 2) Upgrade through the real startup path (base-table ensure + every migration).
        _ = new DatabaseService(_dbPath);

        // 3) The upgraded database keeps every seeded row.
        using (var conn = Open(_dbPath))
        {
            Assert.Equal("Brokerage", Text(conn, $"SELECT Name FROM BudgetAccounts WHERE Id = {accountId}"));
            Assert.Equal(accountNumber, Text(conn, $"SELECT Name FROM BudgetAccounts WHERE Id = {accountId}"));
            Assert.Equal(12500.5, Number(conn, $"SELECT CurrentBalance FROM BudgetAccounts WHERE Id = {accountId}"));
            Assert.Equal(4000.0, Number(conn, $"SELECT CurrentBalance FROM BudgetAccounts WHERE Id = {transferAccountId}"));

            Assert.Equal(25.5, Number(conn, $"SELECT Amount FROM BudgetTransactions WHERE Id = {transactionId}"));
            Assert.Equal("Coffee", Text(conn, $"SELECT Note FROM BudgetTransactions WHERE Id = {transactionId}"));

            // Transfer row (account links survive the 017 indexes).
            Assert.Equal("Move to savings", Text(conn, $"SELECT Note FROM BudgetTransactions WHERE Id = {transferId}"));
            Assert.Equal(transferNumber, Text(conn, $"SELECT Note FROM BudgetTransactions WHERE Id = {transferId}"));
            Assert.Equal((long)transferAccountId, Count(conn, $"SELECT TransferToAccountId FROM BudgetTransactions WHERE Id = {transferId}"));
            Assert.Equal(50.0, Number(conn, $"SELECT TransferToAmount FROM BudgetTransactions WHERE Id = {transferId}"));

            Assert.Equal(25.5, Number(conn, $"SELECT Amount FROM BudgetTransactionSplits WHERE TransactionId = {transactionId}"));
            Assert.Equal("work", Text(conn, $"SELECT Name FROM BudgetTags WHERE Id = {tagId}"));
            Assert.Equal(1L, Count(conn, $"SELECT COUNT(*) FROM BudgetTransactionTags WHERE TransactionId = {transactionId} AND TagId = {tagId}"));

            Assert.Equal("alice", Text(conn, "SELECT Username FROM WebUsers WHERE DiscordUserId = '100001'"));
            Assert.Equal("refresh-hash", Text(conn, "SELECT TokenHash FROM WebRefreshTokens WHERE Username = 'alice'"));

            // Pre-seeded OAuth exchange row survives; the new column is NULL for it.
            Assert.Equal("alice", Text(conn, "SELECT Username FROM WebOAuthExchangeCodes WHERE Code = 'pending-code'"));
            Assert.True(IsNull(conn, "SELECT TokenStamp FROM WebOAuthExchangeCodes WHERE Code = 'pending-code'"));
            Assert.True(IsNull(conn, "SELECT TokenStamp FROM WebRefreshTokens WHERE TokenHash = 'refresh-hash'"));

            // New columns take their defaults/NULL for pre-existing rows.
            Assert.Equal(0L, Count(conn, "SELECT TokenVersion FROM WebUsers WHERE DiscordUserId = '100001'"));
            Assert.True(ColumnNotNull(conn, "WebUsers", "TokenVersion"));

            // 017's indexes exist AND point at the expected columns.
            var budgetIndexes = IndexNames(conn, "BudgetTransactions");
            Assert.Contains("IX_BudgetTransactions_AccountId", budgetIndexes);
            Assert.Contains("IX_BudgetTransactions_TransferToAccountId", budgetIndexes);
            Assert.Contains("IX_BudgetTransactionSplits_TransactionId", IndexNames(conn, "BudgetTransactionSplits"));
            Assert.Equal(new[] { "AccountId" }, IndexColumns(conn, "IX_BudgetTransactions_AccountId"));
            Assert.Equal(new[] { "TransferToAccountId" }, IndexColumns(conn, "IX_BudgetTransactions_TransferToAccountId"));
            Assert.Equal(new[] { "TransactionId" }, IndexColumns(conn, "IX_BudgetTransactionSplits_TransactionId"));

            // Exactly one registry row per migration.
            Assert.Equal((long)DatabaseSchemaMigrations.All.Count, Count(conn, "SELECT COUNT(*) FROM SchemaMigrations"));
            Assert.Equal(
                (long)DatabaseSchemaMigrations.All.Count,
                Count(conn, "SELECT COUNT(*) FROM (SELECT Id FROM SchemaMigrations GROUP BY Id HAVING COUNT(*) = 1)"));
        }

        // 4) No schema drift: the upgraded tables must match a fresh database exactly.
        _ = new DatabaseService(_freshPath);
        using (var upgraded = Open(_dbPath))
        using (var fresh = Open(_freshPath))
        {
            foreach (var table in new[]
                     {
                         "BudgetTransactions", "BudgetTransactionSplits",
                         "WebUsers", "WebRefreshTokens", "WebOAuthExchangeCodes",
                     })
            {
                Assert.Equal(TableInfo(fresh, table), TableInfo(upgraded, table));
                Assert.Equal(IndexNames(fresh, table), IndexNames(upgraded, table));
            }
        }

        // 5) Re-running the full set is a no-op: no throw, no duplicate registry rows, rows intact.
        _ = new DatabaseService(_dbPath);
        using (var conn = Open(_dbPath))
        {
            Assert.Equal((long)DatabaseSchemaMigrations.All.Count, Count(conn, "SELECT COUNT(*) FROM SchemaMigrations"));
            Assert.Equal(1L, Count(conn, "SELECT COUNT(*) FROM WebUsers WHERE DiscordUserId = '100001'"));
            Assert.Equal(2L, Count(conn, "SELECT COUNT(*) FROM BudgetTransactions"));
            Assert.Equal(2L, Count(conn, "SELECT COUNT(*) FROM BudgetAccounts WHERE Id IN " +
                                          $"({accountId}, {transferAccountId})"));
        }
    }

    private static SqliteConnection Open(string path)
    {
        var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();
        return conn;
    }

    /// <summary>
    /// Mirrors the pre-migration base tables from <see cref="DatabaseService"/> (before the Web token/version columns).
    /// </summary>
    private static void CreatePreUpgradeBaseTables(SqliteConnection conn) => Execute(conn, @"
        CREATE TABLE CalendarRecurrenceExceptions (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            CalendarItemId INTEGER NOT NULL,
            InstanceStartUtc TEXT NOT NULL,
            ExceptionKind TEXT NOT NULL DEFAULT 'omit',
            OverrideTitle TEXT,
            OverrideDescription TEXT,
            OverrideNotes TEXT,
            OverrideLink TEXT,
            OverrideInstanceStartUtc TEXT,
            OverrideInstanceEndUtc TEXT,
            InstanceCompleted INTEGER NOT NULL DEFAULT 0,
            UNIQUE(CalendarItemId, InstanceStartUtc)
        );

        CREATE TABLE WebUsers (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            Username TEXT NOT NULL COLLATE NOCASE UNIQUE,
            PasswordHash TEXT NOT NULL,
            DiscordUserId TEXT NOT NULL,
            IsActive INTEGER NOT NULL DEFAULT 1,
            IsAdmin INTEGER NOT NULL DEFAULT 0,
            CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP
        );

        CREATE TABLE WebOAuthExchangeCodes (
            Code TEXT PRIMARY KEY,
            Username TEXT NOT NULL,
            DiscordUserId TEXT NOT NULL,
            ExpiresAt TEXT NOT NULL
        );

        CREATE TABLE WebRefreshTokens (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            TokenHash TEXT NOT NULL COLLATE BINARY UNIQUE,
            Username TEXT NOT NULL COLLATE NOCASE,
            DiscordUserId TEXT NOT NULL,
            ExpiresAt TEXT NOT NULL,
            CreatedAt TEXT NOT NULL
        );

        CREATE INDEX IX_WebRefreshTokens_Username ON WebRefreshTokens(Username);");

    private static int IndexOf(string migrationId)
    {
        for (var i = 0; i < DatabaseSchemaMigrations.All.Count; i++)
        {
            if (DatabaseSchemaMigrations.All[i].Id == migrationId)
                return i;
        }

        throw new InvalidOperationException($"Migration {migrationId} not found.");
    }

    private static void DeleteIfExists(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try
            {
                if (File.Exists(path + suffix))
                    File.Delete(path + suffix);
            }
            catch
            {
                // ignore file lock races on Windows
            }
        }
    }

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long LastRowId(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT last_insert_rowid()";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string Text(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar())!;
    }

    private static double Number(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToDouble(cmd.ExecuteScalar());
    }

    private static long Count(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static bool IsNull(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() is DBNull;
    }

    private static bool ColumnNotNull(SqliteConnection conn, string table, string column)
    {
        foreach (var info in TableInfo(conn, table))
        {
            if (info.Name == column)
                return info.NotNull;
        }

        throw new InvalidOperationException($"Column {table}.{column} not found.");
    }

    private static List<string> IndexNames(SqliteConnection conn, string table)
    {
        var names = new List<string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA index_list('{table}')";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            names.Add(reader.GetString(1));
        // PRAGMA order is not guaranteed to match across databases; compare as a set.
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    private static List<string> IndexColumns(SqliteConnection conn, string index)
    {
        var columns = new List<(int Seq, string Name)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA index_info('{index}')";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            columns.Add((reader.GetInt32(0), reader.GetString(2)));
        columns.Sort((a, b) => a.Seq.CompareTo(b.Seq));
        return columns.Select(c => c.Name).ToList();
    }

    private static List<(string Name, string Type, bool NotNull, string? Default, int Pk)> TableInfo(
        SqliteConnection conn, string table)
    {
        var columns = new List<(string Name, string Type, bool NotNull, string? Default, int Pk)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info('{table}')";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(1);
            var type = reader.GetString(2);
            var notNull = reader.GetInt32(3) != 0;
            var defaultValue = reader.IsDBNull(4) ? null : reader.GetString(4);
            var pk = reader.GetInt32(5);
            columns.Add((name, type, notNull, defaultValue, pk));
        }

        return columns;
    }
}
