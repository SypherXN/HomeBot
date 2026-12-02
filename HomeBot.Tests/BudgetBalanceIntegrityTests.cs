using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

/// <summary>
/// Account balances must equal opening balance + the sum of transactions after every kind of
/// write, money is whole cents everywhere it is stored or totalled, and slice percentages total 100.
/// </summary>
public sealed class BudgetBalanceIntegrityTests : IDisposable
{
    private const ulong Actor = 620_001;

    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly BudgetService _budget;
    private readonly UndoService _undo;

    public BudgetBalanceIntegrityTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_budget_balance_{Guid.NewGuid():N}.db");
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

    private string Text(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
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
        Assert.Single(_budget.GetAccounts(activeOnly: false), a => a.Id == accountId).CurrentBalance;

    private int Tx(int account, string type, string amount, string date = "2026-03-01",
        string currency = "USD", double rate = 1, int? category = null,
        List<BudgetSharePaymentInput>? payments = null, List<BudgetShareChargeInput>? charges = null) =>
        _budget.CreateTransaction(type, amount, category, Actor, date, null, null, null, account, false,
            currency, rate, null, null, Actor, charges, payments);

    private BudgetBalanceReconciliationModel AssertBalanced(string step)
    {
        var report = _budget.ReconcileAccountBalances();
        var bad = string.Join("; ", report.Accounts.Where(a => !a.IsBalanced)
            .Select(a => $"{a.Name}: stored {a.StoredBalance} expected {a.ExpectedBalance}"));
        Assert.True(report.IsBalanced, $"drift after '{step}': {bad} orphans: {string.Join(",", report.OrphanedTransactionIds)}");
        return report;
    }

    private bool Update(int id, string? amount = null, int? account = null, int? transferTo = null,
        string? toAmount = null) =>
        _budget.UpdateTransaction(id, amount, null, null, null, null, null, null, null, null, null, null,
            account, applyAccountId: account.HasValue, applyReceiptUrl: false, Actor,
            transferToAccountId: transferTo, applyTransferToAccountId: transferTo.HasValue,
            transferToAmountInput: toAmount, applyTransferToAmount: toAmount != null);

    // ——— Reconciliation ———

    [Fact]
    public void Reconciliation_is_balanced_after_create_edit_delete_and_undo_sequences()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var savings = _budget.CreateAccount("Savings", "savings", "USD", null, Actor);
        var card = _budget.CreateAccount("Card", "credit", "USD", null, Actor);
        var dash = _budget.CreateAccount("Gift cards", "cash", "USD", null, Actor);
        AssertBalanced("accounts created");

        _budget.SetOpeningBalance(checking, "1000.10", "2026-01-01", Actor);
        _budget.SetOpeningBalance(card, "500", "2026-01-01", Actor);
        _budget.SetOpeningBalance(checking, "1000.20", "2026-01-02", Actor);
        AssertBalanced("opening balances set and re-set");

        var e1 = Tx(checking, "expense", "12.34");
        var e2 = Tx(checking, "expense", "0.10");
        var e3 = Tx(checking, "expense", "0.20");
        var inc = Tx(checking, "income", "2500");
        AssertBalanced("creates");

        var transfer = _budget.CreateTransfer("100", checking, savings, "2026-03-02", "move", Actor);
        var giftCard = _budget.CreateTransfer("80", checking, dash, "2026-03-03", "gift cards", Actor, "100");
        AssertBalanced("transfers");

        // Reimbursement against a shared expense.
        var shared = Tx(checking, "expense", "60", charges: new List<BudgetShareChargeInput>
        {
            new() { OwedByLabel = "Alex", Amount = 20 }
        });
        var charge = Assert.Single(_budget.GetSharesOverview().Open);
        var reimburse = Tx(checking, "income", "20", payments: new List<BudgetSharePaymentInput>
        {
            new() { ChargeId = charge.Id, Amount = 20 }
        });
        AssertBalanced("share + reimbursement");

        Assert.True(Update(e1, amount: "15.55"));
        Assert.True(Update(e2, account: savings));
        Assert.True(Update(inc, amount: "2400.01", account: card));
        Assert.True(Update(transfer, amount: "90", transferTo: dash));
        Assert.True(Update(giftCard, toAmount: "110"));
        Assert.True(Update(shared, amount: "70"));
        AssertBalanced("edits");

        Assert.True(_budget.DeleteTransaction(e3, Actor));
        Assert.True(_budget.DeleteTransaction(transfer, Actor));
        Assert.True(_budget.DeleteTransaction(reimburse, Actor));
        AssertBalanced("deletes");

        // Latest history entry is the reimbursement delete: undo restores it, then walk back further.
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        AssertBalanced("undo of deletes");

        // Undo of creates (reverts the CURRENT edited state of each row).
        for (var i = 0; i < 6; i++)
            Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        AssertBalanced("undo of creates");
    }

    [Fact]
    public void Reconciliation_detects_seeded_drift_and_never_repairs_it()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var savings = _budget.CreateAccount("Savings", "savings", "USD", null, Actor);
        Tx(checking, "expense", "40");
        AssertBalanced("baseline");

        Exec($"UPDATE BudgetAccounts SET CurrentBalance = CurrentBalance + 5.25 WHERE Id={checking}");

        var report = _budget.ReconcileAccountBalances();
        Assert.False(report.IsBalanced);
        Assert.Equal(1, report.DriftedAccountCount);
        var drifted = Assert.Single(report.Accounts, a => !a.IsBalanced);
        Assert.Equal(checking, drifted.AccountId);
        Assert.Equal(-34.75, drifted.StoredBalance);
        Assert.Equal(-40, drifted.ExpectedBalance);
        Assert.Equal(5.25, drifted.Drift);
        Assert.True(Assert.Single(report.Accounts, a => a.AccountId == savings).IsBalanced);

        // Read-only: asking again changes nothing and the stored balance is untouched.
        var again = _budget.ReconcileAccountBalances();
        Assert.Equal(5.25, Assert.Single(again.Accounts, a => a.AccountId == checking).Drift);
        Assert.Equal(-34.75, Balance(checking));
    }

    [Fact]
    public void Reconciliation_treats_half_a_cent_of_float_noise_as_balanced_but_a_cent_as_drift()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        Tx(checking, "income", "100");

        Exec($"UPDATE BudgetAccounts SET CurrentBalance = 100.000000000001 WHERE Id={checking}");
        Assert.True(_budget.ReconcileAccountBalances().IsBalanced);

        Exec($"UPDATE BudgetAccounts SET CurrentBalance = 100.01 WHERE Id={checking}");
        var report = _budget.ReconcileAccountBalances();
        Assert.False(report.IsBalanced);
        Assert.Equal(0.01, Assert.Single(report.Accounts, a => a.AccountId == checking).Drift);
    }

    [Fact]
    public void Reconciliation_reports_rows_pointing_at_missing_accounts_and_foreign_currency_rows()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        Tx(checking, "expense", "10", currency: "EUR", rate: 1.1);
        Exec(@"PRAGMA foreign_keys = OFF;
               INSERT INTO BudgetTransactions (Type, Amount, AccountId, TransactionDate)
               VALUES ('expense', 7, 9999, '2026-03-01')");
        var orphanId = (int)Scalar("SELECT MAX(Id) FROM BudgetTransactions");

        var report = _budget.ReconcileAccountBalances();

        Assert.False(report.IsBalanced);
        Assert.Equal(orphanId, Assert.Single(report.OrphanedTransactionIds));
        Assert.Equal(1, Assert.Single(report.Accounts, a => a.AccountId == checking).CurrencyMismatchCount);
    }

    /// <summary>
    /// The read-only SQL handed to the owner for a backup copy of the real database. Kept here so it is
    /// proven to give the same answer as <see cref="BudgetService.ReconcileAccountBalances"/>.
    /// </summary>
    private const string OperatorReconciliationSql = @"
        WITH default_acct AS (
            SELECT COALESCE((SELECT Id FROM BudgetAccounts WHERE IsActive=1 ORDER BY Id LIMIT 1),
                            (SELECT Id FROM BudgetAccounts ORDER BY Id LIMIT 1), 1) AS id),
        effects AS (
            SELECT COALESCE(t.AccountId, (SELECT id FROM default_acct)) AS acct,
                   CASE LOWER(TRIM(t.Type))
                       WHEN 'expense' THEN -ROUND(t.Amount, 2)
                       WHEN 'income' THEN ROUND(t.Amount, 2)
                       WHEN 'reimbursement' THEN ROUND(t.Amount, 2)
                       WHEN 'opening_balance' THEN ROUND(t.Amount, 2)
                       WHEN 'transfer' THEN CASE WHEN t.TransferToAccountId IS NOT NULL THEN -ROUND(t.Amount, 2) ELSE 0 END
                       ELSE 0 END AS delta
            FROM BudgetTransactions t
            UNION ALL
            SELECT t.TransferToAccountId,
                   ROUND(CASE WHEN COALESCE(t.TransferToAmount, 0) > 0.0001 THEN t.TransferToAmount ELSE t.Amount END, 2)
            FROM BudgetTransactions t
            WHERE LOWER(TRIM(t.Type)) = 'transfer' AND t.TransferToAccountId IS NOT NULL)
        SELECT a.Id, a.Name, a.CurrentBalance AS stored,
               ROUND(COALESCE(SUM(e.delta), 0), 2) AS expected,
               ROUND(a.CurrentBalance - COALESCE(SUM(e.delta), 0), 2) AS drift
        FROM BudgetAccounts a LEFT JOIN effects e ON e.acct = a.Id
        GROUP BY a.Id, a.Name, a.CurrentBalance
        ORDER BY a.Id";

    [Fact]
    public void Operator_sql_gives_the_same_answer_as_the_service()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var savings = _budget.CreateAccount("Savings", "savings", "USD", null, Actor);
        var dash = _budget.CreateAccount("Gift cards", "cash", "USD", null, Actor);
        _budget.SetOpeningBalance(checking, "1000.10", "2026-01-01", Actor);
        Tx(checking, "expense", "12.34");
        Tx(checking, "income", "0.1");
        _budget.CreateTransfer("80", checking, savings, "2026-03-02", "move", Actor);
        _budget.CreateTransfer("80", checking, dash, "2026-03-03", "gift cards", Actor, "100");
        Exec($"UPDATE BudgetAccounts SET CurrentBalance = CurrentBalance - 3.5 WHERE Id={savings}");

        var report = _budget.ReconcileAccountBalances();

        using var conn = new SqliteConnection($"Data Source={_dbPath};Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = OperatorReconciliationSql;
        using var reader = cmd.ExecuteReader();
        var seen = 0;
        while (reader.Read())
        {
            var account = Assert.Single(report.Accounts, a => a.AccountId == reader.GetInt32(0));
            Assert.Equal(account.StoredBalance, reader.GetDouble(2));
            Assert.Equal(account.ExpectedBalance, reader.GetDouble(3));
            Assert.Equal(account.Drift, reader.GetDouble(4));
            seen++;
        }

        Assert.Equal(report.Accounts.Count, seen);
        Assert.Equal(-3.5, Assert.Single(report.Accounts, a => a.AccountId == savings).Drift);
        Assert.Equal(1, report.DriftedAccountCount);
    }

    // ——— Drift bug: type casing ———

    [Fact]
    public void Mixed_case_type_is_stored_lower_case_and_deleting_it_cannot_inflate_the_balance()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);

        var id = Tx(checking, " Expense ", "40");

        Assert.Equal("expense", Text($"SELECT Type FROM BudgetTransactions WHERE Id={id}"));
        Assert.Equal(-40, Balance(checking));
        AssertBalanced("create");

        Assert.True(_budget.DeleteTransaction(id, Actor));
        Assert.Equal(0, Balance(checking));
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        Assert.Equal(-40, Balance(checking));
        AssertBalanced("delete + undo");

        var income = Tx(checking, "INCOME", "100");
        Assert.Equal("income", Text($"SELECT Type FROM BudgetTransactions WHERE Id={income}"));
        Assert.Equal(60, Balance(checking));
        AssertBalanced("income");
    }

    [Fact]
    public void Unknown_or_transfer_type_on_the_plain_create_path_is_rejected_without_a_row()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);

        foreach (var type in new[] { "transfer", "opening_balance", "gift", "" })
            Assert.Throws<ArgumentException>(() => Tx(checking, type, "10"));

        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM BudgetTransactions"));
        Assert.Equal(0, Balance(checking));
    }

    [Fact]
    public void Recurring_rule_with_mixed_case_type_posts_a_lower_case_row_that_reconciles()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var cat = _budget.CreateCategory("Subs", null, null, "household", false, Actor);
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        _budget.CreateRecurring("9.99", cat, Actor, "monthly", today, "Expense", null, null, checking, Actor);

        _budget.ProcessDueRecurring();

        Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM BudgetTransactions WHERE Type='expense' AND CategoryId={cat}"));
        Assert.Equal(-9.99, Balance(checking));
        AssertBalanced("recurring");
    }

    // ——— Recurring rules ———

    private int Rule(string amount, string type, int account) =>
        _budget.CreateRecurring(amount, null, Actor, "monthly", DateTime.UtcNow.ToString("yyyy-MM-dd"),
            type, null, null, account, Actor);

    [Fact]
    public void Creating_a_recurring_rule_with_a_type_or_amount_that_can_never_post_is_rejected()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);

        foreach (var type in new[] { "transfer", "debit", "", "reimbursement", "opening_balance" })
            Assert.Throws<ArgumentException>(() => Rule("10", type, checking));
        foreach (var amount in new[] { "abc", "0", "-5", "1.0/0" })
            Assert.Throws<ArgumentException>(() => Rule(amount, "expense", checking));

        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM BudgetRecurring"));
    }

    [Fact]
    public void Recurring_type_is_normalized_on_create_and_a_bad_amount_edit_is_rejected()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);

        var id = Rule("10", "  INCOME ", checking);

        Assert.Equal("income", Text($"SELECT Type FROM BudgetRecurring WHERE Id={id}"));
        Assert.Throws<ArgumentException>(() =>
            _budget.UpdateRecurring(id, "abc", null, null, null, null, null, null, null, Actor));
        Assert.Throws<ArgumentException>(() =>
            _budget.UpdateRecurring(id, "0", null, null, null, null, null, null, null, Actor));
        Assert.Equal(10, _budget.GetRecurring().Single(r => r.Id == id).Amount);
    }

    [Theory]
    [InlineData("UPDATE BudgetRecurring SET Type='transfer' WHERE Id={0}")]
    [InlineData("UPDATE BudgetRecurring SET Type='' WHERE Id={0}")]
    [InlineData("UPDATE BudgetRecurring SET Amount=0, AmountInput='0' WHERE Id={0}")]
    [InlineData("UPDATE BudgetRecurring SET Amount=0, AmountInput='abc' WHERE Id={0}")]
    public void Due_recurring_rule_that_cannot_post_is_deactivated_once_and_does_not_block_others(string corrupt)
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var broken = Rule("10", "expense", checking);
        var healthy = Rule("4.25", "expense", checking);
        Exec(string.Format(corrupt, broken));
        var dueBefore = Text($"SELECT NextRunDate FROM BudgetRecurring WHERE Id={broken}");

        _budget.ProcessDueRecurring();
        _budget.ProcessDueRecurring();

        Assert.Equal(0, Scalar($"SELECT IsActive FROM BudgetRecurring WHERE Id={broken}"));
        Assert.Equal(dueBefore, Text($"SELECT NextRunDate FROM BudgetRecurring WHERE Id={broken}"));
        Assert.Equal(1, Scalar(
            $"SELECT COUNT(*) FROM BudgetAuditLog WHERE EntityType='recurring' AND EntityId={broken} AND Action='deactivated_invalid'"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM BudgetTransactions"));
        Assert.Equal(1, Scalar($"SELECT IsActive FROM BudgetRecurring WHERE Id={healthy}"));
        Assert.Equal(-4.25, Balance(checking));
        AssertBalanced("recurring");
    }

    [Fact]
    public void Due_recurring_rule_with_a_legacy_mixed_case_type_still_posts_a_lower_case_row()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var id = Rule("10", "expense", checking);
        Exec($"UPDATE BudgetRecurring SET Type='Expense' WHERE Id={id}");

        _budget.ProcessDueRecurring();

        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM BudgetTransactions WHERE Type='expense'"));
        Assert.Equal(-10, Balance(checking));
        Assert.Equal(1, Scalar($"SELECT IsActive FROM BudgetRecurring WHERE Id={id}"));
        AssertBalanced("legacy rule");
    }

    // ——— Legacy rows written by older code (inserted by SQL) ———

    private int LegacyRow(string type, double amount, int? account)
    {
        var acc = account?.ToString() ?? "NULL";
        var amt = amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Exec($"INSERT INTO BudgetTransactions (Type, Amount, AccountId, TransactionDate) VALUES ('{type}', {amt}, {acc}, '2026-03-01')");
        return (int)Scalar("SELECT MAX(Id) FROM BudgetTransactions");
    }

    private void SetStoredBalance(int account, double value) =>
        Exec($"UPDATE BudgetAccounts SET CurrentBalance = {value.ToString(System.Globalization.CultureInfo.InvariantCulture)} WHERE Id={account}");

    private int DefaultAccountId() =>
        (int)Scalar("SELECT Id FROM BudgetAccounts WHERE IsActive=1 ORDER BY Id LIMIT 1");

    [Fact]
    public void Legacy_mixed_case_row_is_flagged_and_edit_delete_undo_never_change_the_drift()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        // Old code stored 'Expense' but never debited the account.
        var id = LegacyRow("Expense", 40, checking);

        var flagged = Assert.Single(_budget.ReconcileAccountBalances().Accounts, a => a.AccountId == checking);
        Assert.False(flagged.IsBalanced);
        Assert.Equal(-40, flagged.ExpectedBalance);
        Assert.Equal(0, flagged.StoredBalance);
        Assert.Equal(40, flagged.Drift);

        double DriftNow() => Assert.Single(_budget.ReconcileAccountBalances().Accounts, a => a.AccountId == checking).Drift;

        Assert.True(Update(id, amount: "50"));
        Assert.Equal(40, DriftNow());

        // Reverting a legacy row cannot throw; the pre-existing gap is carried, never worsened.
        Assert.True(_budget.DeleteTransaction(id, Actor));
        Assert.Equal(40, DriftNow());

        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        Assert.Equal(40, DriftNow());
        Assert.Empty(_budget.ReconcileAccountBalances().OrphanedTransactionIds);
    }

    [Fact]
    public void Legacy_sub_cent_rows_on_the_default_account_reconcile_and_survive_edit_delete_undo()
    {
        var account = DefaultAccountId();
        // Old code added raw amounts: 10.005 income, 5.5 expense, both with no account (default).
        var income = LegacyRow("income", 10.005, null);
        var expense = LegacyRow("expense", 5.5, null);
        SetStoredBalance(account, 10.005 - 5.5);
        AssertBalanced("legacy start");

        Assert.True(Update(expense, amount: "7"));
        AssertBalanced("edit");

        Assert.True(_budget.DeleteTransaction(expense, Actor));
        AssertBalanced("delete");
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        AssertBalanced("undo");

        Assert.True(_budget.DeleteTransaction(income, Actor));
        AssertBalanced("delete legacy sub-cent income");
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        AssertBalanced("undo legacy sub-cent income");
    }

    [Fact]
    public void Legacy_row_on_a_missing_account_is_flagged_deletes_cleanly_and_can_be_moved()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        Exec(@"PRAGMA foreign_keys = OFF;
               INSERT INTO BudgetTransactions (Type, Amount, AccountId, TransactionDate)
               VALUES ('expense', 7, 9999, '2026-03-01'), ('expense', 3, 9999, '2026-03-01')");
        var first = (int)Scalar("SELECT MIN(Id) FROM BudgetTransactions");
        var second = (int)Scalar("SELECT MAX(Id) FROM BudgetTransactions");
        Assert.Equal(new[] { first, second }, _budget.ReconcileAccountBalances().OrphanedTransactionIds);

        // Revert is tolerant of the missing account.
        Assert.True(_budget.DeleteTransaction(first, Actor));
        Assert.Equal(new[] { second }, _budget.ReconcileAccountBalances().OrphanedTransactionIds);

        // Moving the row onto a real account works; the strict re-apply debits it.
        Assert.True(Update(second, account: checking));
        Assert.Equal(-3, Balance(checking));
        AssertBalanced("moved");
    }

    [Fact]
    public void Legacy_row_with_an_unknown_type_has_no_effect_and_deletes_cleanly()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var id = LegacyRow("Gift", 5, checking);

        AssertBalanced("unknown type");
        Assert.True(_budget.DeleteTransaction(id, Actor));
        Assert.Equal(0, Balance(checking));
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        Assert.Equal(0, Balance(checking));
        AssertBalanced("after undo");
    }

    [Fact]
    public void Negative_opening_balance_can_still_be_edited_through_update_transaction()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var opening = _budget.SetOpeningBalance(checking, "100", "2026-01-01", Actor);

        Assert.True(Update(opening, amount: "-50"));
        Assert.Equal(-50, Balance(checking));
        AssertBalanced("negative opening");

        Assert.True(Update(opening, amount: "0"));
        Assert.Equal(0, Balance(checking));
        AssertBalanced("zero opening");

        // Ordinary rows still cannot be edited to zero or negative.
        var expense = Tx(checking, "expense", "5");
        Assert.Throws<ArgumentException>(() => Update(expense, amount: "-1"));
    }

    // ——— Atomicity: a failed balance write must not leave a row behind ———

    [Fact]
    public void Create_on_a_missing_account_fails_and_leaves_no_row()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);

        Assert.ThrowsAny<Exception>(() => Tx(9999, "expense", "10"));

        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM BudgetTransactions"));
        Assert.Equal(0, Balance(checking));
    }

    [Fact]
    public void Update_to_a_missing_account_fails_and_keeps_row_and_balance()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var id = Tx(checking, "expense", "25");

        Assert.ThrowsAny<Exception>(() => Update(id, account: 9999));

        Assert.Equal(-25, Balance(checking));
        Assert.Equal(checking, (int)Scalar($"SELECT AccountId FROM BudgetTransactions WHERE Id={id}"));
        AssertBalanced("failed update");
    }

    [Fact]
    public void Opening_balance_on_a_missing_account_fails_and_leaves_no_row()
    {
        Assert.ThrowsAny<Exception>(() => _budget.SetOpeningBalance(9999, "100", "2026-01-01", Actor));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM BudgetTransactions WHERE Type='opening_balance'"));
    }

    // ——— Cents at the boundary ———

    [Theory]
    [InlineData("10.005", 10.01)]
    [InlineData("1/3", 0.33)]
    [InlineData("2.675", 2.68)]
    [InlineData("0.1+0.2", 0.3)]
    [InlineData("19.994", 19.99)]
    public void Amounts_are_stored_in_whole_cents_half_away_from_zero(string input, double expected)
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);

        var id = Tx(checking, "expense", input);

        var stored = _budget.GetTransactionById(id)!.Amount;
        Assert.Equal(expected, stored);
        Assert.Equal(-expected, Balance(checking));
        AssertBalanced(input);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1.0/0")]
    [InlineData("")]
    public void Unreadable_amounts_are_not_valid_numbers(string input)
    {
        Assert.False(BudgetService.TryEvaluateAmount(input, out _));
        Assert.Equal(0, BudgetService.EvaluateAmount(input));
    }

    [Fact]
    public void A_real_zero_is_still_a_valid_number()
    {
        Assert.True(BudgetService.TryEvaluateAmount("0", out var zero));
        Assert.Equal(0, zero);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-5")]
    public void Editing_an_amount_to_nonsense_is_rejected_and_nothing_changes(string input)
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var id = Tx(checking, "expense", "25");

        Assert.Throws<ArgumentException>(() => Update(id, amount: input));

        Assert.Equal(25, _budget.GetTransactionById(id)!.Amount);
        Assert.Equal(-25, Balance(checking));
    }

    [Fact]
    public void Opening_balance_typo_is_rejected_instead_of_zeroing_the_account()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        _budget.SetOpeningBalance(checking, "500", "2026-01-01", Actor);

        Assert.Throws<ArgumentException>(() => _budget.SetOpeningBalance(checking, "five hundred", "2026-01-02", Actor));

        Assert.Equal(500, Balance(checking));
        AssertBalanced("typo");
    }

    [Fact]
    public void Float_noise_does_not_accumulate_in_the_stored_balance()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);

        Tx(checking, "income", "0.1");
        Tx(checking, "income", "0.2");
        Tx(checking, "expense", "0.3");
        Assert.Equal(0, Balance(checking));
        // The raw stored value is exactly zero, not 5e-17.
        Assert.Equal(1, Scalar($"SELECT CurrentBalance = 0 FROM BudgetAccounts WHERE Id={checking}"));

        var ids = Enumerable.Range(0, 10).Select(_ => Tx(checking, "expense", "0.10")).ToList();
        Assert.Equal(-1.0, Balance(checking));
        foreach (var id in ids)
            Assert.True(_budget.DeleteTransaction(id, Actor));
        Assert.Equal(0, Balance(checking));
        AssertBalanced("noise");
    }

    // ——— Report totals and percentages ———

    [Fact]
    public void Month_totals_are_exact_cents()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        Tx(checking, "expense", "0.1");
        Tx(checking, "expense", "0.2");
        Tx(checking, "expense", "0.1");
        Tx(checking, "income", "0.4");

        var summary = _budget.GetMonthSummary("2026-03", null, null, null);

        Assert.Equal(0.4, summary.TotalExpenses);
        Assert.Equal(0.4, summary.TotalIncome);
        Assert.Equal(0, summary.Net);
    }

    [Fact]
    public void Foreign_currency_lines_round_to_cents_before_they_are_totalled()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        // 10 x 1.0833 = 10.833 -> 10.83 per line; two lines are 21.66, not 21.666.
        Tx(checking, "expense", "10", currency: "EUR", rate: 1.0833);
        Tx(checking, "expense", "10", currency: "EUR", rate: 1.0833);

        var summary = _budget.GetMonthSummary("2026-03", null, null, null);

        Assert.Equal(21.66, summary.TotalExpenses);
    }

    [Fact]
    public void Category_and_user_slices_total_exactly_one_hundred_percent()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var cats = new[] { "A", "B", "C" }.Select(n => _budget.CreateCategory(n, null, null, "household", false, Actor)).ToArray();
        foreach (var c in cats)
            Tx(checking, "expense", "10", category: c);

        var byCategory = _budget.GetSummaryByCategory("2026-03", null, null);
        Assert.Equal(3, byCategory.Count);
        Assert.Equal(1000m, byCategory.Sum(s => (decimal)s.Percent * 10));
        Assert.All(byCategory, s => Assert.InRange(s.Percent, 33.3, 33.4));
        Assert.Equal(30, byCategory.Sum(s => s.Total));

        var byUser = _budget.GetSummaryByUser("2026-03", null, null);
        Assert.Equal(100.0, Assert.Single(byUser).Percent);
    }

    [Fact]
    public void Slice_percentages_total_one_hundred_for_awkward_amounts()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var amounts = new[] { "0.01", "0.02", "0.03", "13.37", "7.77", "3.33", "99.99" };
        for (var i = 0; i < amounts.Length; i++)
        {
            var c = _budget.CreateCategory($"Cat{i}", null, null, "household", false, Actor);
            Tx(checking, "expense", amounts[i], category: c);
        }

        var slices = _budget.GetSummaryByCategory("2026-03", null, null);

        Assert.Equal(amounts.Length, slices.Count);
        Assert.Equal(1000m, slices.Sum(s => (decimal)s.Percent * 10));
    }

    [Fact]
    public void Envelope_remaining_is_exact_cents()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var cat = _budget.CreateCategory("Food", null, null, "household", false, Actor);
        Tx(checking, "expense", "0.1", category: cat);
        Tx(checking, "expense", "0.2", category: cat);
        _budget.SetEnvelope("2026-03", cat, 0.3, Actor);

        var envelope = Assert.Single(_budget.GetEnvelopes("2026-03", null));

        Assert.Equal(0.3, envelope.ActualAmount);
        Assert.Equal(0, envelope.Remaining);
    }

    // ——— Pure helpers ———

    [Theory]
    [InlineData(1.005, 1.01)]
    [InlineData(-1.005, -1.01)]
    [InlineData(0.125, 0.13)]
    [InlineData(-0.125, -0.13)]
    [InlineData(2.675, 2.68)]
    [InlineData(0.004, 0)]
    [InlineData(5, 5)]
    public void Round_is_half_away_from_zero_to_cents(double input, double expected) =>
        Assert.Equal(expected, BudgetMoney.Round(input));

    [Fact]
    public void Sum_adds_in_decimal_so_float_noise_cancels()
    {
        Assert.Equal(0, BudgetMoney.Sum(new[] { 0.1, 0.2, -0.3 }));
        Assert.Equal(1.0, BudgetMoney.Sum(Enumerable.Repeat(0.1, 10)));
        Assert.Equal(0, BudgetMoney.Sum(Array.Empty<double>()));
    }

    [Fact]
    public void AllocatePercents_totals_exactly_100_and_is_deterministic()
    {
        var thirds = BudgetMoney.AllocatePercents(new[] { 10.0, 10.0, 10.0 });
        Assert.Equal(new[] { 33.4, 33.3, 33.3 }, thirds);

        var rng = new Random(7);
        for (var run = 0; run < 200; run++)
        {
            var totals = Enumerable.Range(0, rng.Next(1, 12)).Select(_ => rng.Next(1, 100_000) / 100.0).ToArray();
            var shares = BudgetMoney.AllocatePercents(totals);
            Assert.Equal(1000m, shares.Sum(s => (decimal)s * 10));
            Assert.All(shares, s => Assert.True(s >= 0));
            Assert.Equal(shares, BudgetMoney.AllocatePercents(totals));
        }
    }

    [Fact]
    public void AllocatePercents_handles_empty_zero_and_single_inputs()
    {
        Assert.Empty(BudgetMoney.AllocatePercents(Array.Empty<double>()));
        Assert.Equal(new[] { 0.0, 0.0 }, BudgetMoney.AllocatePercents(new[] { 0.0, 0.0 }));
        Assert.Equal(new[] { 100.0 }, BudgetMoney.AllocatePercents(new[] { 42.42 }));
        Assert.Equal(new[] { 100.0, 0.0 }, BudgetMoney.AllocatePercents(new[] { 5.0, 0.0 }));
    }
}
