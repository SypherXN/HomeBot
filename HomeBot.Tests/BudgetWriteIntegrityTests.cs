using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

/// <summary>
/// Budget write integrity: scheduled charges are exactly-once and never land on an undo stack,
/// CSV import is all-or-nothing, and update/delete read the row under the write lock.
/// </summary>
public sealed class BudgetWriteIntegrityTests : IDisposable
{
    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly BudgetService _budget;
    private readonly UndoService _undo;
    private const ulong Actor = 410_001;

    public BudgetWriteIntegrityTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_budget_integrity_{Guid.NewGuid():N}.db");
        var sc = new ServiceCollection();
        sc.AddSingleton(_ => new DatabaseService(_dbPath));
        sc.AddSingleton<ConfigService>();
        sc.AddSingleton<UndoService>();
        sc.AddSingleton<BudgetService>();
        _services = sc.BuildServiceProvider();
        _budget = _services.GetRequiredService<BudgetService>();
        _undo = _services.GetRequiredService<UndoService>();
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }
        catch
        {
            // best-effort
        }
    }

    private long Scalar(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void Exec(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private double Balance(int accountId) =>
        Assert.Single(_budget.GetAccounts(), a => a.Id == accountId).CurrentBalance;

    private int DefaultAccountId() =>
        (int)Scalar("SELECT Id FROM BudgetAccounts WHERE IsActive=1 ORDER BY Id LIMIT 1");

    private int Expense(int accountId, string amount, int? categoryId = null) =>
        _budget.CreateTransaction("expense", amount, categoryId, Actor, "2026-03-01", null, null, null,
            accountId, false, "USD", 1, null, null, Actor);

    private static string Today => DateTime.UtcNow.ToString("yyyy-MM-dd");

    // ——— Defect 1: recurring ———

    [Fact]
    public void Due_recurring_occurrence_charges_exactly_once_across_two_runs()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var cat = _budget.CreateCategory("Subs", null, null, "household", false, Actor);
        var ruleId = _budget.CreateRecurring("9.99", cat, Actor, "monthly", Today, "expense", null, null, account, Actor);

        _budget.ProcessDueRecurring();
        _budget.ProcessDueRecurring();

        Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM BudgetTransactions WHERE CategoryId={cat}"));
        Assert.Equal(-9.99, Balance(account), 6);
        var rule = Assert.Single(_budget.GetRecurring(), r => r.Id == ruleId);
        Assert.Equal(DateTime.UtcNow.Date.AddMonths(1).ToString("yyyy-MM-dd"), rule.NextRunDate);
    }

    [Fact]
    public void Overlapping_recurring_runs_charge_once()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var cat = _budget.CreateCategory("Subs", null, null, "household", false, Actor);
        _budget.CreateRecurring("20", cat, Actor, "monthly", Today, "expense", null, null, account, Actor);

        using var barrier = new Barrier(4);
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            barrier.SignalAndWait();
            _budget.ProcessDueRecurring();
        })).ToArray();
        Task.WaitAll(tasks);

        Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM BudgetTransactions WHERE CategoryId={cat}"));
        Assert.Equal(-20, Balance(account), 6);
    }

    [Fact]
    public void Scheduled_charge_does_not_become_the_users_latest_undo_target()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var cat = _budget.CreateCategory("Subs", null, null, "household", false, Actor);
        var manualId = Expense(account, "5");
        var before = _undo.GetLastAction(Actor);
        Assert.Equal(manualId, before!.Value.entityId);
        var actionLogBefore = Scalar("SELECT COUNT(*) FROM ActionLog");

        _budget.CreateRecurring("9.99", cat, Actor, "monthly", Today, "expense", null, null, account, Actor);
        _budget.ProcessDueRecurring();

        Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM BudgetTransactions WHERE CategoryId={cat}"));
        Assert.Equal(actionLogBefore, Scalar("SELECT COUNT(*) FROM ActionLog"));
        var after = _undo.GetLastAction(Actor);
        Assert.Equal(manualId, after!.Value.entityId);
        // The audit trail keeps a record, attributed to the system rather than the user.
        Assert.Equal(1, Scalar(
            "SELECT COUNT(*) FROM BudgetAuditLog WHERE Action='recurring_create' AND ActorUserId=0"));
    }

    [Fact]
    public void Recurring_failure_after_insert_rolls_back_charge_balance_and_next_date()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var cat = _budget.CreateCategory("Subs", null, null, "household", false, Actor);
        var ruleId = _budget.CreateRecurring("9.99", cat, Actor, "monthly", Today, "expense", null, null, account, Actor);

        // The audit insert is the last statement before commit; failing it must undo everything.
        Exec("DROP TABLE BudgetAuditLog");
        _budget.ProcessDueRecurring();

        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM BudgetTransactions WHERE CategoryId={cat}"));
        Assert.Equal(0, Balance(account), 6);
        Assert.Equal(Today, Assert.Single(_budget.GetRecurring(), r => r.Id == ruleId).NextRunDate);
    }

    // ——— Defect 2: CSV import ———

    private const string CsvHeader = "Id,Type,Date,Amount,Currency,Category,SpentByUserId,Merchant,Note,Tags";

    [Fact]
    public void Csv_import_with_one_malformed_row_writes_nothing_and_names_the_line()
    {
        var account = DefaultAccountId();
        _budget.CreateCategory("Food", null, null, "household", false, Actor);
        var rowsBefore = Scalar("SELECT COUNT(*) FROM BudgetTransactions");
        var logBefore = Scalar("SELECT COUNT(*) FROM ActionLog");

        // Physical lines: 1 header, 2 ok, 3 blank, 4 ok, 5 bad amount.
        var csv = string.Join("\n", CsvHeader,
            "1,expense,2026-03-01,10,USD,Food,,Cafe,lunch,",
            "",
            "2,expense,2026-03-02,11,USD,Food,,Cafe,dinner,",
            "3,expense,2026-03-03,not-a-number,USD,Food,,Cafe,oops,");

        var ex = Assert.Throws<BudgetCsvImportException>(() => _budget.ImportCsv(csv, Actor, Actor));

        Assert.Equal(5, ex.Line);
        Assert.Contains("line 5", ex.Message);
        Assert.Equal(rowsBefore, Scalar("SELECT COUNT(*) FROM BudgetTransactions"));
        Assert.Equal(logBefore, Scalar("SELECT COUNT(*) FROM ActionLog"));
        Assert.Equal(0, Balance(account), 6);
    }

    [Theory]
    [InlineData("1,transfer,2026-03-01,10,USD,,,,,", "type")]
    [InlineData("1,expense,2026-03-01,10,USD,NoSuchCategory,,,,", "category")]
    [InlineData("1,expense,2026-03-01,10,DOLLARS,,,,,", "currency")]
    [InlineData("1,expense,someday,10,USD,,,,,", "date")]
    [InlineData("1,expense,2026-03-01,10,USD,,abc,,,", "SpentByUserId")]
    [InlineData("1,expense,2026-03-01", "columns")]
    [InlineData("1,expense,2026-03-01,10,USD,,,\"unterminated,,", "quote")]
    public void Csv_import_rejects_unusable_rows_explicitly(string row, string expectedFragment)
    {
        _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        _budget.CreateCategory("Food", null, null, "household", false, Actor);

        var ex = Assert.Throws<BudgetCsvImportException>(
            () => _budget.ImportCsv(CsvHeader + "\n" + row, Actor, Actor));

        Assert.Equal(2, ex.Line);
        Assert.Contains(expectedFragment, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM BudgetTransactions"));
    }

    [Fact]
    public void Csv_import_failure_mid_write_rolls_back_every_row()
    {
        var account = DefaultAccountId();
        var csv = string.Join("\n", CsvHeader,
            "1,expense,2026-03-01,10,USD,,,A,,",
            "2,expense,2026-03-02,11,USD,,,B,,");

        // Validation passes; the in-transaction audit insert fails after the first row was inserted.
        Exec("DROP TABLE BudgetAuditLog");
        Assert.ThrowsAny<Exception>(() => _budget.ImportCsv(csv, Actor, Actor));

        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM BudgetTransactions"));
        Assert.Equal(0, Balance(account), 6);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM ActionLog"));
    }

    [Fact]
    public void Csv_import_commits_all_rows_and_keeps_currency_category_and_tags()
    {
        var account = DefaultAccountId();
        var food = _budget.CreateCategory("Food", null, null, "household", false, Actor);
        _budget.SetExchangeRate("EUR", "USD", 1.25, "2026-01-01", Actor);

        var csv = string.Join("\r\n", CsvHeader,
            "1,expense,2026-03-01,10,EUR,Food,,Cafe,\"lunch, big\",coffee|work",
            "2,income,2026-03-02,100,,,,Employer,pay,");

        var count = _budget.ImportCsv(csv, Actor, Actor);

        Assert.Equal(2, count);
        var page = _budget.GetTransactions(0, "2026-03", null, null, null);
        var expense = Assert.Single(page.Items, t => t.Type == "expense");
        Assert.Equal("EUR", expense.Currency);
        Assert.Equal(1.25, expense.ExchangeRateToHome, 6);
        Assert.Equal(food, expense.CategoryId);
        Assert.Equal("lunch, big", expense.Note);
        Assert.Contains("coffee", expense.Tags);
        Assert.Contains("work", expense.Tags);
        var income = Assert.Single(page.Items, t => t.Type == "income");
        Assert.Equal("USD", income.Currency);
        Assert.Equal(90, Balance(account), 6);
    }

    // ——— Defect 3: update / delete under the write lock ———

    [Fact]
    public void Concurrent_deletes_of_one_transaction_revert_the_balance_once()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);

        for (var round = 0; round < 15; round++)
        {
            var id = Expense(account, "25");
            Assert.Equal(-25, Balance(account), 6);

            using var barrier = new Barrier(2);
            var results = new bool[2];
            Task.WaitAll(Enumerable.Range(0, 2).Select(i => Task.Run(() =>
            {
                barrier.SignalAndWait();
                results[i] = _budget.DeleteTransaction(id, Actor);
            })).ToArray());

            // One delete wins; the loser finds nothing to delete and reports false (a conflict).
            Assert.Equal(1, results.Count(r => r));
            Assert.Equal(1, results.Count(r => !r));
            Assert.Null(_budget.GetTransactionById(id));
            Assert.Equal(0, Balance(account), 6);
        }
    }

    [Fact]
    public void Update_racing_delete_never_double_applies_the_balance()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);

        for (var round = 0; round < 15; round++)
        {
            var id = Expense(account, "25");

            using var barrier = new Barrier(2);
            var updated = false;
            var deleted = false;
            var update = Task.Run(() =>
            {
                barrier.SignalAndWait();
                updated = _budget.UpdateTransaction(
                    id, "40", null, null, null, null, null, null, null, null, null, null, null,
                    applyAccountId: false, applyReceiptUrl: false, Actor);
            });
            var delete = Task.Run(() =>
            {
                barrier.SignalAndWait();
                deleted = _budget.DeleteTransaction(id, Actor);
            });
            Task.WaitAll(update, delete);

            // Whichever order they ran in, the row is gone and nothing is left on the account.
            Assert.True(deleted);
            Assert.Null(_budget.GetTransactionById(id));
            Assert.Equal(0, Balance(account), 6);
        }
    }

    [Fact]
    public void Concurrent_updates_leave_balance_consistent_with_the_final_amount()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);

        for (var round = 0; round < 10; round++)
        {
            var id = Expense(account, "25");
            var before = Balance(account);

            using var barrier = new Barrier(2);
            Task.WaitAll(new[] { "40", "60" }.Select(amount => Task.Run(() =>
            {
                barrier.SignalAndWait();
                Assert.True(_budget.UpdateTransaction(
                    id, amount, null, null, null, null, null, null, null, null, null, null, null,
                    applyAccountId: false, applyReceiptUrl: false, Actor));
            })).ToArray());

            var row = _budget.GetTransactionById(id)!;
            Assert.True(row.Amount is 40 or 60);
            // Account moved by exactly (25 -> final amount): the revert used the row it replaced.
            Assert.Equal(before + 25 - row.Amount, Balance(account), 6);
            _budget.DeleteTransaction(id, Actor);
        }
    }

    [Fact]
    public void Delete_of_missing_transaction_is_a_no_op_that_touches_no_balance()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        Expense(account, "25");

        Assert.False(_budget.DeleteTransaction(99_999, Actor));

        Assert.Equal(-25, Balance(account), 6);
    }
}
