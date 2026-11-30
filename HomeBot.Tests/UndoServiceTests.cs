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
