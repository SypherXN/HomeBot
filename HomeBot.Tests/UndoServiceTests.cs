using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

/// <summary>
/// Regression tests for undo history consumption: the selected history row, its reversal and
/// the history delete must be one atomic unit on one connection.
/// </summary>
public sealed class UndoServiceTests : IDisposable
{
    private const ulong Actor = 500_001;

    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly DatabaseService _db;
    private readonly UndoService _undo;
    private readonly BudgetService _budget;

    public UndoServiceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_undo_{Guid.NewGuid():N}.db");
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);

        var sc = new ServiceCollection();
        sc.AddSingleton(_ => new DatabaseService(_dbPath));
        sc.AddSingleton<ConfigService>();
        sc.AddSingleton<UndoService>();
        sc.AddSingleton<BudgetService>();
        _services = sc.BuildServiceProvider();

        _db = _services.GetRequiredService<DatabaseService>();
        _undo = _services.GetRequiredService<UndoService>();
        _budget = _services.GetRequiredService<BudgetService>();
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(_dbPath))
                File.Delete(_dbPath);
        }
        catch
        {
            // best-effort
        }
    }

    [Fact]
    public void Undo_rolls_back_restore_when_history_delete_fails()
    {
        _undo.LogAction(Actor, "delete", "buy", 7001, BuyDeleteJson("Milk"));

        // Make the history delete fail after the reversal has already inserted the row.
        Exec("CREATE TRIGGER BlockActionLogDelete BEFORE DELETE ON ActionLog " +
             "BEGIN SELECT RAISE(ABORT, 'history delete blocked'); END;");

        var result = _undo.ApplyLastUndo(Actor);

        Assert.False(result.IsSuccess);
        Assert.False(result.IsNothingToUndo);
        Assert.NotNull(result.Message);

        // The reversal must be rolled back and the history row kept for a later retry.
        Assert.Equal(0, Count("SELECT COUNT(*) FROM BuyItems WHERE Id = 7001"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM ActionLog WHERE UserId = 500001"));
        Assert.NotNull(_undo.GetLastAction(Actor));
    }

    [Fact]
    public void Undo_restores_and_deletes_the_row_it_selected()
    {
        _undo.LogAction(Actor, "delete", "buy", 7101, BuyDeleteJson("Older"));
        var olderId = LatestLogId();
        _undo.LogAction(Actor, "delete", "buy", 7102, BuyDeleteJson("Newer"));
        var newerId = LatestLogId();
        Assert.True(newerId > olderId);

        Exec("CREATE TABLE DeletedLog (Id INTEGER)");
        Exec("CREATE TRIGGER RecordActionLogDelete AFTER DELETE ON ActionLog " +
             "BEGIN INSERT INTO DeletedLog (Id) VALUES (OLD.Id); END;");

        var first = _undo.ApplyLastUndo(Actor);

        Assert.True(first.IsSuccess);
        Assert.Equal(1, Count("SELECT COUNT(*) FROM BuyItems WHERE Id = 7102"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM BuyItems WHERE Id = 7101"));
        Assert.Equal(olderId, Count("SELECT Id FROM ActionLog WHERE UserId = 500001"));
        // The row that was reversed is the row that was deleted, not merely the newest one.
        Assert.Equal(newerId, Count("SELECT Id FROM DeletedLog"));

        var second = _undo.ApplyLastUndo(Actor);
        Assert.True(second.IsSuccess);
        Assert.Equal(1, Count("SELECT COUNT(*) FROM BuyItems WHERE Id = 7101"));

        var third = _undo.ApplyLastUndo(Actor);
        Assert.True(third.IsNothingToUndo);
    }

    [Fact]
    public void Undo_consumes_selected_row_when_history_grows_mid_undo()
    {
        _undo.LogAction(Actor, "delete", "buy", 7201, BuyDeleteJson("Bread"));
        var selectedId = LatestLogId();

        // Simulates another writer logging a newer undoable row while this undo is running.
        Exec("CREATE TRIGGER InjectActionLog AFTER INSERT ON BuyItems " +
             "BEGIN INSERT INTO ActionLog (UserId, ActionType, EntityType, EntityId, Data) " +
             "VALUES (500001, 'delete', 'buy', 9999, '{}'); END;");

        var result = _undo.ApplyLastUndo(Actor);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, Count("SELECT COUNT(*) FROM BuyItems WHERE Id = 7201"));
        // Only the selected row is consumed; the row added mid-undo stays undoable.
        Assert.Equal(0, Count($"SELECT COUNT(*) FROM ActionLog WHERE Id = {selectedId}"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM ActionLog WHERE EntityId = 9999"));
    }

    [Fact]
    public void Undo_restores_deleted_budget_transaction_and_balance()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var txId = _budget.CreateTransaction(
            "expense",
            "25",
            null,
            Actor,
            "2026-03-01",
            null,
            null,
            null,
            account,
            false,
            "USD",
            1,
            null,
            null,
            Actor);
        Assert.Equal(-25, Assert.Single(_budget.GetAccounts(), a => a.Id == account).CurrentBalance);

        _budget.DeleteTransaction(txId, Actor);
        Assert.Equal(0, Assert.Single(_budget.GetAccounts(), a => a.Id == account).CurrentBalance);

        var result = _undo.ApplyLastUndo(Actor);

        Assert.True(result.IsSuccess);
        Assert.NotNull(_budget.GetTransactionById(txId));
        Assert.Equal(-25, Assert.Single(_budget.GetAccounts(), a => a.Id == account).CurrentBalance);
    }

    [Fact]
    public void Undo_rejects_deleted_expense_after_account_becomes_investment_and_keeps_history_for_retry()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var txId = _budget.CreateTransaction(
            "expense", "25", null, Actor, "2026-03-01",
            null, null, null, account, false, "USD", 1, null, null, Actor);
        _budget.DeleteTransaction(txId, Actor);

        Assert.True(_budget.UpdateAccount(account, null, "investment", null, null, null, false, Actor));

        var rejected = _undo.ApplyLastUndo(Actor);
        Assert.False(rejected.IsSuccess);
        Assert.False(rejected.IsNothingToUndo);
        Assert.Null(_budget.GetTransactionById(txId));
        Assert.Equal(0, Assert.Single(_budget.GetAccounts(), a => a.Id == account).CurrentBalance);
        Assert.NotNull(_undo.GetLastAction(Actor));

        Assert.True(_budget.UpdateAccount(account, null, "checking", null, null, null, false, Actor));

        var retried = _undo.ApplyLastUndo(Actor);
        Assert.True(retried.IsSuccess);
        Assert.NotNull(_budget.GetTransactionById(txId));
        Assert.Equal(-25, Assert.Single(_budget.GetAccounts(), a => a.Id == account).CurrentBalance);
    }

    [Fact]
    public void Undo_rejects_deleted_expense_after_account_currency_changes()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var txId = _budget.CreateTransaction(
            "expense", "25", null, Actor, "2026-03-01",
            null, null, null, account, false, "USD", 1, null, null, Actor);
        _budget.DeleteTransaction(txId, Actor);
        var logId = LatestLogId();

        Assert.True(_budget.UpdateAccount(account, null, null, "EUR", null, null, false, Actor));

        var rejected = _undo.ApplyLastUndo(Actor);
        Assert.False(rejected.IsSuccess);
        Assert.False(rejected.IsNothingToUndo);
        Assert.Equal("❌ Cannot restore transaction: account currency has changed.", rejected.Message);
        Assert.Null(_budget.GetTransactionById(txId));
        Assert.Equal(0, Assert.Single(_budget.GetAccounts(), a => a.Id == account).CurrentBalance);
        var retained = _undo.GetLastAction(Actor);
        Assert.NotNull(retained);
        Assert.Equal(("delete", "budget", txId), (retained.Value.actionType, retained.Value.entityType, retained.Value.entityId));
        Assert.Equal(logId, LatestLogId());
        Assert.Equal(1, Count($"SELECT COUNT(*) FROM ActionLog WHERE Id = {logId}"));
    }

    [Fact]
    public void Undo_allows_deleted_foreign_currency_expense_when_account_currency_is_unchanged()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var txId = _budget.CreateTransaction(
            "expense", "25", null, Actor, "2026-03-01",
            null, null, null, account, false, "EUR", 1.1, null, null, Actor);
        Assert.Equal(-25, Assert.Single(_budget.GetAccounts(), a => a.Id == account).CurrentBalance);

        _budget.DeleteTransaction(txId, Actor);
        Assert.Equal(0, Assert.Single(_budget.GetAccounts(), a => a.Id == account).CurrentBalance);

        var result = _undo.ApplyLastUndo(Actor);
        Assert.True(result.IsSuccess);
        var restored = _budget.GetTransactionById(txId);
        Assert.NotNull(restored);
        Assert.Equal("EUR", restored!.Currency);
        Assert.Equal(-25, Assert.Single(_budget.GetAccounts(), a => a.Id == account).CurrentBalance);
    }

    [Fact]
    public void Undo_rejects_legacy_null_account_expense_when_default_account_changes_currency()
    {
        Exec("INSERT INTO BudgetTransactions (Id, Type, Amount, SpentByUserId, AccountId, TransactionDate, Currency, ExchangeRateToHome) " +
             $"VALUES (8101, 'expense', 30, {Actor}, NULL, '2026-03-01', 'USD', 1)");
        Assert.True(_budget.DeleteTransaction(8101, Actor));
        var logId = LatestLogId();

        Assert.True(_budget.UpdateAccount(1, null, null, "EUR", null, null, false, Actor));

        var rejected = _undo.ApplyLastUndo(Actor);
        Assert.False(rejected.IsSuccess);
        Assert.Equal("❌ Cannot restore transaction: account currency has changed.", rejected.Message);
        Assert.Null(_budget.GetTransactionById(8101));
        Assert.Equal(logId, LatestLogId());
        Assert.Equal(1, Count($"SELECT COUNT(*) FROM ActionLog WHERE Id = {logId}"));
    }

    [Fact]
    public void Undo_rejects_null_account_expense_after_default_moves_to_another_usd_account()
    {
        Exec("INSERT INTO BudgetTransactions (Id, Type, Amount, SpentByUserId, AccountId, TransactionDate, Currency, ExchangeRateToHome) " +
             $"VALUES (8102, 'expense', 30, {Actor}, NULL, '2026-03-01', 'USD', 1)");
        Assert.True(_budget.DeleteTransaction(8102, Actor));
        var logId = LatestLogId();

        var acct2 = _budget.CreateAccount("Second USD Checking", "checking", "USD", null, Actor);
        Assert.True(_budget.SetAccountActive(1, false, Actor));

        var rejected = _undo.ApplyLastUndo(Actor);
        Assert.False(rejected.IsSuccess);
        Assert.Equal("❌ Cannot restore transaction: default account has changed since it was deleted.", rejected.Message);
        Assert.Null(_budget.GetTransactionById(8102));
        Assert.Equal(0, Assert.Single(_budget.GetAccounts(), a => a.Id == acct2).CurrentBalance);
        Assert.Equal(logId, LatestLogId());
        Assert.Equal(1, Count($"SELECT COUNT(*) FROM ActionLog WHERE Id = {logId}"));
    }

    [Fact]
    public void Undo_restores_explicit_account_expense_and_cross_currency_transfer_when_unchanged()
    {
        var usd = _budget.CreateAccount("USD Checking", "checking", "USD", null, Actor);
        var eur = _budget.CreateAccount("EUR Checking", "checking", "EUR", null, Actor);

        var expenseId = _budget.CreateTransaction(
            "expense", "20", null, Actor, "2026-03-01",
            null, null, null, usd, false, "USD", 1, null, null, Actor);
        Assert.True(_budget.DeleteTransaction(expenseId, Actor));
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        Assert.NotNull(_budget.GetTransactionById(expenseId));
        Assert.Equal(-20, Assert.Single(_budget.GetAccounts(), a => a.Id == usd).CurrentBalance);

        var transferId = _budget.CreateTransfer("100", usd, eur, "2026-03-01", null, Actor, toAmountInput: "92");
        Assert.Equal(-120, Assert.Single(_budget.GetAccounts(), a => a.Id == usd).CurrentBalance);
        Assert.Equal(92, Assert.Single(_budget.GetAccounts(), a => a.Id == eur).CurrentBalance);

        Assert.True(_budget.DeleteTransaction(transferId, Actor));
        Assert.Equal(-20, Assert.Single(_budget.GetAccounts(), a => a.Id == usd).CurrentBalance);
        Assert.Equal(0, Assert.Single(_budget.GetAccounts(), a => a.Id == eur).CurrentBalance);

        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        var restoredTransfer = _budget.GetTransactionById(transferId);
        Assert.NotNull(restoredTransfer);
        Assert.Equal(92, restoredTransfer!.TransferToAmount);
        Assert.Equal(-120, Assert.Single(_budget.GetAccounts(), a => a.Id == usd).CurrentBalance);
        Assert.Equal(92, Assert.Single(_budget.GetAccounts(), a => a.Id == eur).CurrentBalance);
    }

    [Fact]
    public void Undo_rejects_deleted_valuation_after_account_leaves_investment()
    {
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var txId = _budget.SetInvestmentValue(invest, "100", "2026-03-01", Actor).Id;
        Assert.True(_budget.DeleteTransaction(txId, Actor));
        var logId = LatestLogId();

        Assert.True(_budget.UpdateAccount(invest, null, "checking", null, null, null, false, Actor));

        var rejected = _undo.ApplyLastUndo(Actor);
        Assert.False(rejected.IsSuccess);
        Assert.Equal("❌ Cannot restore investment valuation to a non-investment account.", rejected.Message);
        Assert.Null(_budget.GetTransactionById(txId));
        Assert.Equal(logId, LatestLogId());
        Assert.Equal(1, Count($"SELECT COUNT(*) FROM ActionLog WHERE Id = {logId}"));
    }

    [Fact]
    public void Undo_rejects_deleted_transfer_with_missing_or_identical_endpoints()
    {
        var acct2 = _budget.CreateAccount("Savings", "checking", "USD", null, Actor);

        // Missing destination account on restore
        var txId = _budget.CreateTransfer("40", 1, acct2, "2026-03-01", null, Actor);
        Assert.True(_budget.DeleteTransaction(txId, Actor));
        Exec($"DELETE FROM BudgetAccounts WHERE Id = {acct2}");

        var missingDest = _undo.ApplyLastUndo(Actor);
        Assert.False(missingDest.IsSuccess);
        Assert.Equal("❌ Cannot restore transfer: destination account no longer exists.", missingDest.Message);
        Assert.Null(_budget.GetTransactionById(txId));

        // NULL destination account on restore
        _undo.LogAction(Actor, "delete", "budget", 8201, System.Text.Json.JsonSerializer.Serialize(new BudgetTransactionListItemModel
        {
            Id = 8201,
            Type = "transfer",
            Amount = 25,
            SpentByUserId = Actor,
            AccountId = 1,
            TransferToAccountId = null,
            TransactionDate = "2026-03-01",
            Currency = "USD",
            ExchangeRateToHome = 1
        }));
        var nullDestLogId = LatestLogId();
        var nullDest = _undo.ApplyLastUndo(Actor);
        Assert.False(nullDest.IsSuccess);
        Assert.Equal("❌ Cannot restore transfer: destination account is missing.", nullDest.Message);
        Assert.Equal(nullDestLogId, LatestLogId());
        Assert.Equal(1, Count($"SELECT COUNT(*) FROM ActionLog WHERE Id = {nullDestLogId}"));

        // Legacy NULL-account transfer (without AccountIdAtDelete) becomes a self-transfer after default account changes
        var acct3 = _budget.CreateAccount("Backup", "checking", "USD", null, Actor);
        _undo.LogAction(Actor, "delete", "budget", 8202, System.Text.Json.JsonSerializer.Serialize(new BudgetTransactionListItemModel
        {
            Id = 8202,
            Type = "transfer",
            Amount = 50,
            SpentByUserId = Actor,
            AccountId = null,
            TransferToAccountId = acct3,
            TransactionDate = "2026-03-01",
            Currency = "USD",
            ExchangeRateToHome = 1
        }));
        var logId = LatestLogId();

        Assert.True(_budget.SetAccountActive(1, false, Actor));
        var selfTransfer = _undo.ApplyLastUndo(Actor);
        Assert.False(selfTransfer.IsSuccess);
        Assert.Equal("❌ Cannot restore transfer: source and destination accounts cannot be the same.", selfTransfer.Message);
        Assert.Null(_budget.GetTransactionById(8202));
        Assert.Equal(logId, LatestLogId());
        Assert.Equal(1, Count($"SELECT COUNT(*) FROM ActionLog WHERE Id = {logId}"));
    }

    [Fact]
    public void Undo_reports_busy_when_another_writer_holds_the_lock()
    {
        // The connection-string constructor is the supported way to bound the lock wait; the
        // undo connection then gives up after ~1s instead of the 30s default.
        var path = Path.Combine(Path.GetTempPath(), $"homebot_undo_busy_{Guid.NewGuid():N}.db");
        try
        {
            var db = new DatabaseService($"Data Source={path};Default Timeout=1");
            var undo = new UndoService(db);
            undo.LogAction(Actor, "delete", "buy", 7301, BuyDeleteJson("Eggs"));

            // A second writer's BEGIN IMMEDIATE makes this undo's BEGIN IMMEDIATE fail.
            using var blocker = db.GetConnection();
            blocker.Open();
            using var blockerTx = blocker.BeginTransaction(deferred: false);

            var result = undo.ApplyLastUndo(Actor);

            Assert.False(result.IsSuccess);
            Assert.False(result.IsNothingToUndo);
            Assert.Contains("busy", result.Message ?? "", StringComparison.OrdinalIgnoreCase);

            // Nothing was reversed or consumed.
            Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM ActionLog WHERE UserId = 500001"));
            blockerTx.Rollback();
            Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM BuyItems WHERE Id = 7301"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // best-effort
            }
        }
    }

    private static string BuyDeleteJson(string name) =>
        JsonSerializer.Serialize(new BuyUndoModel { Name = name, Quantity = "1", Status = "active" });

    private long LatestLogId() =>
        Count("SELECT Id FROM ActionLog WHERE UserId = 500001 ORDER BY Id DESC LIMIT 1");

    private void Exec(string sql)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Count(string sql) => Count(_db, sql);

    private static long Count(DatabaseService db, string sql)
    {
        using var conn = db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
