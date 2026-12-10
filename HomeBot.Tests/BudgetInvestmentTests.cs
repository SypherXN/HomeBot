using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

/// <summary>
/// Investment accounts: transfers in are neither spend nor income, a value update moves the balance
/// through the same effects the reconciliation report reads, the trend agrees with the balances,
/// spend can never land on an investment account, and the income series (kind=income) leaves the
/// default spend series untouched.
///
/// Note: a fresh database seeds one "Household" checking account (Id 1). Tests that need an
/// investment account to be the lowest-Id active account archive it first.
/// </summary>
public sealed class BudgetInvestmentTests : IDisposable
{
    private const ulong Actor = 730_001;
    private const string TestToken = "budget-investment-token";

    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly BudgetService _budget;
    private readonly UndoService _undo;

    public BudgetInvestmentTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_budget_invest_{Guid.NewGuid():N}.db");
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

    private static string MonthKey(int monthsAgo) => DateTime.UtcNow.AddMonths(-monthsAgo).ToString("yyyy-MM");

    /// <summary>A day inside the month that is never in the future.</summary>
    private static string DayIn(int monthsAgo) =>
        monthsAgo == 0 ? DateTime.UtcNow.ToString("yyyy-MM-dd") : MonthKey(monthsAgo) + "-15";

    private double Balance(int accountId) =>
        Assert.Single(_budget.GetAccounts(activeOnly: false), a => a.Id == accountId).CurrentBalance;

    private void AssertBalanced(string step) => AssertBalanced(_budget, step);

    private static void AssertBalanced(BudgetService budget, string step)
    {
        var report = budget.ReconcileAccountBalances();
        var bad = string.Join("; ", report.Accounts.Where(a => !a.IsBalanced)
            .Select(a => $"{a.Name}: stored {a.StoredBalance} expected {a.ExpectedBalance}"));
        Assert.True(report.IsBalanced, $"drift after '{step}': {bad}");
    }

    private int Tx(int account, string type, string amount, string date, int? category = null) =>
        _budget.CreateTransaction(type, amount, category, Actor, date, null, null, null, account, false,
            "USD", 1, null, null, Actor);

    /// <summary>The exact call /budget-add makes: no account, so the default-account fallback decides.</summary>
    private int BudgetAddStyle(string type, string amount, int? category = null) =>
        _budget.CreateTransaction(type, amount, category, Actor, DayIn(0), null, null, null, null, false,
            "USD", 1, null, null, Actor);

    private bool MoveToAccount(int id, int account) =>
        _budget.UpdateTransaction(id, null, null, null, null, null, null, null, null, null, null, null,
            account, applyAccountId: true, applyReceiptUrl: false, Actor);

    private long Count(string sql)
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

    /// <summary>Archives the seeded Household account so a later investment account is the lowest-Id active one.</summary>
    private (int Invest, int Checking) InvestmentFirstThenChecking()
    {
        Assert.True(_budget.SetAccountActive(1, false, Actor));
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        Assert.True(invest < checking);
        return (invest, checking);
    }

    // ——— Core behavior ———

    [Fact]
    public void Transfer_into_investment_leaves_spend_and_income_unchanged()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var groceries = _budget.CreateCategory("Groceries", null, null, "household", false, Actor);
        _budget.SetOpeningBalance(checking, "5000", DayIn(0), Actor);
        Tx(checking, "expense", "40", DayIn(0), groceries);
        Tx(checking, "income", "300", DayIn(0));

        var month = MonthKey(0);
        var before = _budget.GetMonthSummary(month, null, null, null);
        var sliceJsonBefore = JsonSerializer.Serialize(_budget.GetSummaryByCategory(month, null, null));
        var userJsonBefore = JsonSerializer.Serialize(_budget.GetSummaryByUser(month, null, null));

        _budget.CreateTransfer("750", checking, invest, DayIn(0), "monthly contribution", Actor);

        var after = _budget.GetMonthSummary(month, null, null, null);
        Assert.Equal(before.TotalExpenses, after.TotalExpenses);
        Assert.Equal(before.TotalIncome, after.TotalIncome);
        Assert.Equal(before.Net, after.Net);
        Assert.Equal(40, after.TotalExpenses);
        Assert.Equal(300, after.TotalIncome);

        Assert.Equal(750, after.InvestedThisMonth);
        Assert.Equal(750, after.InvestmentBalance);
        Assert.Equal(0, before.InvestedThisMonth);
        Assert.Equal(750, Balance(invest));
        Assert.Equal(4510, Balance(checking));

        // The spend slices are exactly what they were, and they are not empty (so this compares real rows).
        var slices = _budget.GetSummaryByCategory(month, null, null);
        Assert.Equal("Groceries", Assert.Single(slices).Label);
        Assert.Equal(sliceJsonBefore, JsonSerializer.Serialize(slices));
        Assert.Equal(userJsonBefore, JsonSerializer.Serialize(_budget.GetSummaryByUser(month, null, null)));
        AssertBalanced("transfer into investment");
    }

    [Fact]
    public void SetInvestmentValue_moves_balance_and_reconciliation_stays_balanced()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        _budget.SetOpeningBalance(checking, "2000", DayIn(0), Actor);
        _budget.CreateTransfer("1000", checking, invest, DayIn(0), null, Actor);

        var up = _budget.SetInvestmentValue(invest, "1250.50", DayIn(0), Actor);
        Assert.Equal(250.50, up.Delta);
        Assert.Equal(1250.50, up.Balance);
        Assert.Equal(1250.50, Balance(invest));
        Assert.Equal(DayIn(0), up.AsOfDate);
        AssertBalanced("value up");

        var down = _budget.SetInvestmentValue(invest, "1100", DayIn(0), Actor);
        Assert.Equal(-150.50, down.Delta);
        Assert.Equal(1100, Balance(invest));
        AssertBalanced("value down");

        var summary = _budget.GetMonthSummary(MonthKey(0), null, null, null);
        Assert.Equal(0, summary.TotalExpenses);
        Assert.Equal(0, summary.TotalIncome);
        Assert.Equal(1000, summary.InvestedThisMonth);
        Assert.Equal(1100, summary.InvestmentBalance);

        // Zero is a legitimate total; the stored delta empties the account.
        Assert.Equal(-1100, _budget.SetInvestmentValue(invest, "0", DayIn(0), Actor).Delta);
        Assert.Equal(0, Balance(invest));
        AssertBalanced("value zero");
    }

    [Fact]
    public void SetInvestmentValue_rejects_bad_input_without_writing()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var rows = Count("SELECT COUNT(*) FROM BudgetTransactions");

        Assert.Throws<ArgumentException>(() => _budget.SetInvestmentValue(checking, "100", DayIn(0), Actor));
        Assert.Throws<KeyNotFoundException>(() => _budget.SetInvestmentValue(9999, "100", DayIn(0), Actor));
        Assert.Throws<ArgumentException>(() => _budget.SetInvestmentValue(invest, "-5", DayIn(0), Actor));
        Assert.Throws<ArgumentException>(() => _budget.SetInvestmentValue(invest, "abc", DayIn(0), Actor));
        Assert.Throws<ArgumentException>(() => _budget.SetInvestmentValue(invest, "1/0", DayIn(0), Actor));
        Assert.Throws<ArgumentException>(() => _budget.SetInvestmentValue(invest, "", DayIn(0), Actor));
        Assert.Throws<ArgumentException>(() => _budget.SetInvestmentValue(invest, "100", "not-a-date", Actor));
        Assert.Throws<ArgumentException>(() =>
            _budget.SetInvestmentValue(invest, "100", DateTime.UtcNow.AddDays(30).ToString("yyyy-MM-dd"), Actor));

        Assert.Equal(rows, Count("SELECT COUNT(*) FROM BudgetTransactions"));
        Assert.Equal(0, Balance(invest));
        AssertBalanced("rejected value updates");
    }

    // ——— Blocker 1: no backdated value updates ———

    [Fact]
    public void SetInvestmentValue_rejects_a_date_earlier_than_the_accounts_latest_activity()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var other = _budget.CreateAccount("IRA", "investment", "USD", null, Actor);

        // Latest activity is a transfer INTO the account dated today (it is only the destination side).
        _budget.CreateTransfer("1000", checking, invest, DayIn(0), null, Actor);
        var rows = Count("SELECT COUNT(*) FROM BudgetTransactions");

        var ex = Assert.Throws<ArgumentException>(() => _budget.SetInvestmentValue(invest, "1200", DayIn(1), Actor));
        Assert.Contains(DayIn(0), ex.Message);
        Assert.Equal(rows, Count("SELECT COUNT(*) FROM BudgetTransactions"));
        Assert.Equal(1000, Balance(invest));

        // The same day is fine; after that, the valuation itself is the latest activity.
        _budget.SetInvestmentValue(invest, "1200", DayIn(0), Actor);
        Assert.Throws<ArgumentException>(() => _budget.SetInvestmentValue(invest, "1300", DayIn(1), Actor));
        Assert.Equal(1200, Balance(invest));

        // The source side of a transfer counts too.
        _budget.CreateTransfer("200", invest, checking, DayIn(0), null, Actor);
        Assert.Throws<ArgumentException>(() => _budget.SetInvestmentValue(invest, "900", DayIn(2), Actor));

        // An account whose activity is old accepts a later date, and other accounts are not affected.
        _budget.SetOpeningBalance(other, "500", DayIn(2), Actor);
        var ok = _budget.SetInvestmentValue(other, "550", DayIn(1), Actor);
        Assert.Equal(50, ok.Delta);
        Assert.Throws<ArgumentException>(() => _budget.SetInvestmentValue(other, "560", DayIn(2), Actor));
        AssertBalanced("backdated rejections");

        // Every month-end value the trend reports matches what was stored.
        var trend = _budget.GetInvestmentTrend(3);
        Assert.Equal(Balance(invest) + Balance(other), trend[^1].Value);
    }

    // ——— Blocker 2: spend never lands on an investment account ———

    [Fact]
    public void Default_account_fallback_skips_investment_accounts_for_budget_add_style_creates()
    {
        var (invest, checking) = InvestmentFirstThenChecking();

        var expenseId = BudgetAddStyle("expense", "25");
        var incomeId = BudgetAddStyle("income", "100");

        Assert.Equal(checking, _budget.GetTransactionById(expenseId)!.AccountId);
        Assert.Equal(checking, _budget.GetTransactionById(incomeId)!.AccountId);
        Assert.Equal(0, Balance(invest));
        Assert.Equal(75, Balance(checking));
        AssertBalanced("default account fallback");

        // Deleting and undoing a row that has an account keeps the balances reconciled.
        Assert.True(_budget.DeleteTransaction(expenseId, Actor));
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        Assert.Equal(75, Balance(checking));
        AssertBalanced("default account fallback undo");
    }

    [Fact]
    public void Expense_income_and_reimbursement_targeting_an_investment_account_are_rejected()
    {
        var (invest, checking) = InvestmentFirstThenChecking();
        var rows = Count("SELECT COUNT(*) FROM BudgetTransactions");

        Assert.Throws<ArgumentException>(() => Tx(invest, "expense", "10", DayIn(0)));
        Assert.Throws<ArgumentException>(() => Tx(invest, "income", "10", DayIn(0)));

        // A reimbursement (income applied to a share charge) is rejected the same way.
        Tx(checking, "expense", "60", DayIn(0));
        var shared = _budget.CreateTransaction("expense", "60", null, Actor, DayIn(0), null, null, null, checking, false,
            "USD", 1, null, null, Actor, new List<BudgetShareChargeInput> { new() { OwedByLabel = "Alex", Amount = 20 } });
        var charge = Assert.Single(_budget.GetSharesOverview().Open);
        var rowsBeforeReimburse = Count("SELECT COUNT(*) FROM BudgetTransactions");
        Assert.Throws<ArgumentException>(() => _budget.CreateTransaction(
            "income", "20", null, Actor, DayIn(0), null, null, null, invest, false, "USD", 1, null, null, Actor,
            null, new List<BudgetSharePaymentInput> { new() { ChargeId = charge.Id, Amount = 20 } }));
        Assert.Equal(rowsBeforeReimburse, Count("SELECT COUNT(*) FROM BudgetTransactions"));
        Assert.Equal(rows + 2, rowsBeforeReimburse);

        // Editing an existing row onto an investment account is rejected and changes nothing.
        var spend = Tx(checking, "expense", "5", DayIn(0));
        var checkingBefore = Balance(checking);
        Assert.Throws<ArgumentException>(() => MoveToAccount(spend, invest));
        Assert.Equal(checking, _budget.GetTransactionById(spend)!.AccountId);
        Assert.Equal(checkingBefore, Balance(checking));
        Assert.Equal(0, Balance(invest));
        _ = shared;

        // Transfers, opening balances and value updates are exactly what the account is for.
        _budget.CreateTransfer("100", checking, invest, DayIn(0), null, Actor);
        _budget.SetOpeningBalance(invest, "150", DayIn(1), Actor);
        _budget.SetInvestmentValue(invest, "400", DayIn(0), Actor);
        Assert.Equal(400, Balance(invest));
        AssertBalanced("rejected spend, allowed transfers");
    }

    [Fact]
    public void Recurring_rules_cannot_target_or_fall_back_to_an_investment_account()
    {
        var (invest, checking) = InvestmentFirstThenChecking();
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");

        Assert.Throws<ArgumentException>(() =>
            _budget.CreateRecurring("9.99", null, Actor, "monthly", today, "expense", null, null, invest, Actor));

        var ruleId = _budget.CreateRecurring("9.99", null, Actor, "monthly", "2099-01-01", "expense", null, null, checking, Actor);
        Assert.Throws<ArgumentException>(() => _budget.UpdateRecurring(
            ruleId, null, null, null, null, null, null, null, null, Actor, invest, applyAccountId: true));

        // No account on the rule: the fallback is the first non-investment account, not the lowest Id.
        var fallbackRule = _budget.CreateRecurring("12", null, Actor, "monthly", today, "expense", null, null, null, Actor);
        _budget.ProcessDueRecurring();
        Assert.Equal(1, Count($"SELECT COUNT(*) FROM BudgetTransactions WHERE Type='expense' AND AccountId={checking}"));
        Assert.Equal(0, Count($"SELECT COUNT(*) FROM BudgetTransactions WHERE AccountId={invest}"));
        Assert.Equal(-12, Balance(checking));
        _ = fallbackRule;

        // A rule that already points at an investment account (retyped afterwards) charges nothing
        // and is switched off instead of failing on every tick.
        var staleRule = _budget.CreateRecurring("7", null, Actor, "monthly", today, "expense", null, null, checking, Actor);
        Exec($"UPDATE BudgetRecurring SET AccountId={invest} WHERE Id={staleRule}");
        _budget.ProcessDueRecurring();
        Assert.Equal(0, Count($"SELECT IsActive FROM BudgetRecurring WHERE Id={staleRule}"));
        Assert.Equal(0, Count($"SELECT COUNT(*) FROM BudgetTransactions WHERE AccountId={invest}"));
        Assert.Equal(-12, Balance(checking));
        AssertBalanced("recurring vs investment account");
    }

    [Fact]
    public void Csv_import_uses_the_non_investment_default_account_and_rejects_when_none_exists()
    {
        var (invest, checking) = InvestmentFirstThenChecking();
        var csv = "Id,Type,Date,Amount,Currency,Category,SpentByUserId,Merchant,Note,Tags\n" +
                  $"0,expense,{DayIn(0)},12.50,USD,,,Corner store,,\n" +
                  $"0,income,{DayIn(0)},40,USD,,,Refund,,\n";
        Assert.Equal(2, _budget.ImportCsv(csv, Actor, Actor));
        Assert.Equal(0, Count($"SELECT COUNT(*) FROM BudgetTransactions WHERE AccountId={invest}"));
        Assert.Equal(2, Count($"SELECT COUNT(*) FROM BudgetTransactions WHERE AccountId={checking}"));
        Assert.Equal(27.5, Balance(checking));
        AssertBalanced("csv import");

        // With only investment accounts left there is nowhere valid to put the rows: nothing is imported.
        Exec("UPDATE BudgetAccounts SET AccountType='investment'");
        var rows = Count("SELECT COUNT(*) FROM BudgetTransactions");
        Assert.Throws<ArgumentException>(() => _budget.ImportCsv(csv, Actor, Actor));
        Assert.Equal(rows, Count("SELECT COUNT(*) FROM BudgetTransactions"));
    }

    // ——— Majors ———

    [Fact]
    public void Non_usd_valuation_keeps_the_account_currency_and_reconciles_without_a_mismatch()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var euro = _budget.CreateAccount("Euro fund", "investment", "EUR", null, Actor);
        _budget.CreateTransfer("1000", checking, euro, DayIn(0), null, Actor);

        var result = _budget.SetInvestmentValue(euro, "1200", DayIn(0), Actor);
        Assert.Equal("EUR", _budget.GetTransactionById(result.Id)!.Currency);

        var report = _budget.ReconcileAccountBalances();
        Assert.True(report.IsBalanced);
        var account = Assert.Single(report.Accounts, a => a.AccountId == euro);
        Assert.Equal(0, account.CurrencyMismatchCount);
        Assert.Equal(1200, account.StoredBalance);
    }

    [Fact]
    public void SetInvestmentValue_rejects_an_archived_account_without_writing()
    {
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        _budget.SetOpeningBalance(invest, "500", DayIn(1), Actor);
        Assert.True(_budget.SetAccountActive(invest, false, Actor));
        var rows = Count("SELECT COUNT(*) FROM BudgetTransactions");

        var ex = Assert.Throws<ArgumentException>(() => _budget.SetInvestmentValue(invest, "600", DayIn(0), Actor));
        Assert.Contains("archived", ex.Message);
        Assert.Equal(rows, Count("SELECT COUNT(*) FROM BudgetTransactions"));
        Assert.Equal(500, Balance(invest));

        // Restored, it works again.
        Assert.True(_budget.SetAccountActive(invest, true, Actor));
        Assert.Equal(100, _budget.SetInvestmentValue(invest, "600", DayIn(0), Actor).Delta);
    }

    [Fact]
    public void SetInvestmentValue_with_the_same_idempotency_key_writes_once_and_replays_the_result()
    {
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        _budget.SetOpeningBalance(invest, "400", DayIn(1), Actor);
        var created = new List<bool>();

        var first = _budget.SetInvestmentValue(invest, "500", DayIn(0), Actor, "retry-key-1", c => created.Add(c));
        var retry = _budget.SetInvestmentValue(invest, "500", DayIn(0), Actor, "retry-key-1", c => created.Add(c));

        Assert.Equal(new[] { true, false }, created.ToArray());
        Assert.Equal(first.Id, retry.Id);
        Assert.Equal(100, first.Delta);
        Assert.Equal(first.Delta, retry.Delta);
        Assert.Equal(500, retry.Balance);
        Assert.Equal(DayIn(0), retry.AsOfDate);
        Assert.Equal(1, Count("SELECT COUNT(*) FROM BudgetTransactions WHERE Type='valuation'"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM BudgetAuditLog WHERE Action='investment_value'"));
        Assert.Equal(500, Balance(invest));
        AssertBalanced("idempotent retry");

        // A different key is a different request.
        var other = _budget.SetInvestmentValue(invest, "500", DayIn(0), Actor, "retry-key-2");
        Assert.NotEqual(first.Id, other.Id);
        Assert.Equal(0, other.Delta);

        // Replaying a key whose row was deleted must not silently succeed.
        Assert.True(_budget.DeleteTransaction(first.Id, Actor));
        Assert.Throws<BudgetConflictException>(() =>
            _budget.SetInvestmentValue(invest, "500", DayIn(0), Actor, "retry-key-1"));
    }

    // ——— Trend ———

    [Fact]
    public void Investment_trend_month_end_value_equals_latest_valuation_and_contributed_excludes_spend()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        _budget.SetOpeningBalance(checking, "10000", DayIn(2), Actor);

        _budget.CreateTransfer("1000", checking, invest, DayIn(2), null, Actor);
        _budget.SetInvestmentValue(invest, "1100", DayIn(2), Actor);

        _budget.CreateTransfer("500", checking, invest, DayIn(1), null, Actor);
        _budget.SetInvestmentValue(invest, "1700", DayIn(1), Actor);

        // This month: ordinary spend (not contributed) and a withdrawal.
        Tx(checking, "expense", "50", DayIn(0));
        _budget.CreateTransfer("200", invest, checking, DayIn(0), null, Actor);

        var trend = _budget.GetInvestmentTrend(3);
        Assert.Equal(new[] { MonthKey(2), MonthKey(1), MonthKey(0) }, trend.Select(p => p.Month).ToArray());

        Assert.Equal(1100, trend[0].Value);
        Assert.Equal(1000, trend[0].Contributed);
        Assert.Equal(0, trend[0].Withdrawn);
        Assert.Equal(100, trend[0].Gain);

        Assert.Equal(1700, trend[1].Value);
        Assert.Equal(500, trend[1].Contributed);
        Assert.Equal(100, trend[1].Gain);

        Assert.Equal(1500, trend[2].Value);
        Assert.Equal(0, trend[2].Contributed);
        Assert.Equal(200, trend[2].Withdrawn);
        Assert.Equal(0, trend[2].Gain);

        // The trend can never disagree with the stored balance or the reconciliation report.
        Assert.Equal(Balance(invest), trend[^1].Value);
        AssertBalanced("trend scenario");

        // A window that starts later still carries earlier history into the first point.
        var narrow = _budget.GetInvestmentTrend(1);
        var only = Assert.Single(narrow);
        Assert.Equal(1500, only.Value);
        Assert.Equal(0, only.Contributed);
    }

    [Fact]
    public void Investment_trend_is_empty_of_value_without_investment_accounts_and_ignores_other_accounts()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        _budget.SetOpeningBalance(checking, "300", DayIn(0), Actor);
        var savings = _budget.CreateAccount("Savings", "savings", "USD", null, Actor);
        _budget.CreateTransfer("100", checking, savings, DayIn(0), null, Actor);

        var trend = _budget.GetInvestmentTrend(2);
        Assert.Equal(2, trend.Count);
        Assert.All(trend, p =>
        {
            Assert.Equal(0, p.Value);
            Assert.Equal(0, p.Contributed);
            Assert.Equal(0, p.Gain);
        });
        Assert.Equal(0, _budget.GetMonthSummary(MonthKey(0), null, null, null).InvestmentBalance);
    }

    [Fact]
    public void Investment_trend_counts_an_opening_balance_as_contributed_and_carries_quiet_months()
    {
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        _budget.SetOpeningBalance(invest, "1000", DayIn(2), Actor);
        _budget.SetInvestmentValue(invest, "1100", DayIn(1), Actor);

        var trend = _budget.GetInvestmentTrend(3);
        Assert.Equal(1000, trend[0].Value);
        Assert.Equal(1000, trend[0].Contributed);
        Assert.Equal(0, trend[0].Gain);

        Assert.Equal(1100, trend[1].Value);
        Assert.Equal(0, trend[1].Contributed);
        Assert.Equal(100, trend[1].Gain);

        // A month with no activity still has a point and carries the value forward.
        Assert.Equal(MonthKey(0), trend[2].Month);
        Assert.Equal(1100, trend[2].Value);
        Assert.Equal(0, trend[2].Contributed);
        Assert.Equal(0, trend[2].Withdrawn);
        Assert.Equal(0, trend[2].Gain);

        // An opening balance is starting capital, not money invested this month.
        Assert.Equal(0, _budget.GetMonthSummary(MonthKey(2), null, null, null).InvestedThisMonth);
    }

    [Fact]
    public void Investment_trend_treats_investment_to_investment_transfers_as_internal()
    {
        var a = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var b = _budget.CreateAccount("IRA", "investment", "USD", null, Actor);
        _budget.SetOpeningBalance(a, "1000", DayIn(1), Actor);

        _budget.CreateTransfer("400", a, b, DayIn(0), null, Actor);
        var moved = _budget.GetInvestmentTrend(2);
        Assert.Equal(1000, moved[1].Value);
        Assert.Equal(0, moved[1].Contributed);
        Assert.Equal(0, moved[1].Withdrawn);
        Assert.Equal(0, moved[1].Gain);
        Assert.Equal(0, _budget.GetMonthSummary(MonthKey(0), null, null, null).InvestedThisMonth);

        // A fee on the move (received less than sent) is a loss, not a withdrawal.
        _budget.CreateTransfer("100", a, b, DayIn(0), null, Actor, "90");
        var fee = _budget.GetInvestmentTrend(2);
        Assert.Equal(990, fee[1].Value);
        Assert.Equal(0, fee[1].Contributed);
        Assert.Equal(0, fee[1].Withdrawn);
        Assert.Equal(-10, fee[1].Gain);
        Assert.Equal(Balance(a) + Balance(b), fee[1].Value);
        AssertBalanced("investment to investment");
    }

    [Fact]
    public void Investment_trend_sums_multiple_accounts_and_keeps_archived_history()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var a = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var b = _budget.CreateAccount("IRA", "investment", "USD", null, Actor);
        _budget.CreateTransfer("1000", checking, a, DayIn(1), null, Actor);
        _budget.CreateTransfer("500", checking, b, DayIn(1), null, Actor);
        _budget.SetInvestmentValue(a, "1100", DayIn(0), Actor);
        _budget.SetInvestmentValue(b, "450", DayIn(0), Actor);

        var trend = _budget.GetInvestmentTrend(2);
        Assert.Equal(1500, trend[0].Value);
        Assert.Equal(1500, trend[0].Contributed);
        Assert.Equal(0, trend[0].Gain);
        Assert.Equal(1550, trend[1].Value);
        Assert.Equal(0, trend[1].Contributed);
        Assert.Equal(50, trend[1].Gain);

        // Archiving an account keeps its history in every month; only the live balance drops it.
        Assert.True(_budget.SetAccountActive(b, false, Actor));
        var archived = _budget.GetInvestmentTrend(2);
        Assert.Equal(1500, archived[0].Value);
        Assert.Equal(1500, archived[0].Contributed);
        Assert.Equal(1550, archived[1].Value);
        Assert.Equal(1100, _budget.GetMonthSummary(MonthKey(0), null, null, null).InvestmentBalance);
        Assert.Equal(Balance(a) + Balance(b), archived[1].Value);

        // Moving the archived account's money into the active one is internal, not a new contribution.
        _budget.CreateTransfer("450", b, a, DayIn(0), null, Actor);
        var moved = _budget.GetInvestmentTrend(2);
        Assert.Equal(1550, moved[1].Value);
        Assert.Equal(0, moved[1].Contributed);
        Assert.Equal(0, moved[1].Withdrawn);
        Assert.Equal(50, moved[1].Gain);
        Assert.Equal(1550, _budget.GetMonthSummary(MonthKey(0), null, null, null).InvestmentBalance);
        AssertBalanced("archived investment history");
    }

    [Fact]
    public void Investment_trend_reports_a_negative_gain_and_a_loss_does_not_count_as_a_withdrawal()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        _budget.CreateTransfer("1000", checking, invest, DayIn(1), null, Actor);
        _budget.SetInvestmentValue(invest, "900", DayIn(0), Actor);

        var trend = _budget.GetInvestmentTrend(2);
        Assert.Equal(900, trend[1].Value);
        Assert.Equal(-100, trend[1].Gain);
        Assert.Equal(0, trend[1].Withdrawn);
        Assert.Equal(0, trend[1].Contributed);
    }

    [Fact]
    public void Investment_trend_last_point_includes_future_dated_rows_so_it_equals_the_balance()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        _budget.CreateTransfer("1000", checking, invest, DayIn(0), null, Actor);
        _budget.CreateTransfer("300", checking, invest, "2099-01-15", null, Actor);

        var trend = _budget.GetInvestmentTrend(2);
        Assert.Equal(0, trend[0].Value); // last month: nothing yet, and the future rows are not pulled back
        Assert.Equal(1300, Balance(invest));
        Assert.Equal(Balance(invest), trend[^1].Value);
        Assert.Equal(1300, trend[^1].Contributed);
        AssertBalanced("future dated rows");
    }

    // ——— Delete / undo ———

    [Fact]
    public void Valuation_rows_survive_delete_and_undo_with_balance_reverted()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        _budget.SetOpeningBalance(checking, "3000", DayIn(0), Actor);
        _budget.CreateTransfer("1000", checking, invest, DayIn(0), null, Actor);

        var update = _budget.SetInvestmentValue(invest, "1400", DayIn(0), Actor);
        Assert.Equal(1400, Balance(invest));
        var row = Assert.IsType<BudgetTransactionListItemModel>(_budget.GetTransactionById(update.Id));
        Assert.Equal("valuation", row.Type);
        Assert.Equal(400, row.Amount);
        Assert.Equal("Value update", row.Note);

        // A value update is create/delete only.
        Assert.Throws<ArgumentException>(() => _budget.UpdateTransaction(
            update.Id, "5", null, null, null, null, null, null, null, null, null, null,
            null, applyAccountId: false, applyReceiptUrl: false, Actor));
        Assert.Equal(1400, Balance(invest));

        // Delete reverts the value; undoing the delete restores both the row and the value.
        Assert.True(_budget.DeleteTransaction(update.Id, Actor));
        Assert.Equal(1000, Balance(invest));
        AssertBalanced("valuation deleted");
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        Assert.Equal(1400, Balance(invest));
        Assert.Equal(1, Count($"SELECT COUNT(*) FROM BudgetTransactions WHERE Id={update.Id} AND Type='valuation'"));
        AssertBalanced("valuation delete undone");

        // Undoing the create itself reverts the value and removes the row.
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        Assert.Equal(1000, Balance(invest));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM BudgetTransactions WHERE Type='valuation'"));
        AssertBalanced("valuation create undone");

        // A loss survives the same round trip with its sign.
        var loss = _budget.SetInvestmentValue(invest, "900", DayIn(0), Actor);
        Assert.Equal(-100, loss.Delta);
        Assert.True(_budget.DeleteTransaction(loss.Id, Actor));
        Assert.Equal(1000, Balance(invest));
        Assert.True(_undo.ApplyLastUndo(Actor).IsSuccess);
        Assert.Equal(900, Balance(invest));
        AssertBalanced("loss delete undone");
    }

    // ——— Income series ———

    [Fact]
    public void Summary_kind_income_returns_income_rows_only_and_default_is_unchanged()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var groceries = _budget.CreateCategory("Groceries", null, null, "household", false, Actor);
        var salary = _budget.CreateCategory("Salary", null, null, "household", false, Actor);
        var month = MonthKey(0);

        Tx(checking, "expense", "40", DayIn(0), groceries);
        Tx(checking, "income", "300", DayIn(0), salary);
        Tx(checking, "income", "200", DayIn(0), salary);
        _budget.CreateTransfer("100", checking, invest, DayIn(0), null, Actor);

        var spendDefault = _budget.GetSummaryByCategory(month, null, null);
        Assert.Equal(
            JsonSerializer.Serialize(spendDefault),
            JsonSerializer.Serialize(_budget.GetSummaryByCategory(month, null, null, "expense")));
        var spend = Assert.Single(spendDefault);
        Assert.Equal("Groceries", spend.Label);
        Assert.Equal(40, spend.Total);

        var income = Assert.Single(_budget.GetSummaryByCategory(month, null, null, "income"));
        Assert.Equal("Salary", income.Label);
        Assert.Equal(500, income.Total);
        Assert.Equal(100, income.Percent);

        var byUserDefault = Assert.Single(_budget.GetSummaryByUser(month, null, null));
        Assert.Equal(40, byUserDefault.Total);
        var byUserIncome = Assert.Single(_budget.GetSummaryByUser(month, null, null, "INCOME"));
        Assert.Equal(500, byUserIncome.Total);
        Assert.Equal(Actor.ToString(), byUserIncome.Key);

        Assert.Throws<ArgumentException>(() => _budget.GetSummaryByCategory(month, null, null, "investment"));
        Assert.Throws<ArgumentException>(() => _budget.GetSummaryByUser(month, null, null, "bogus"));
    }

    [Fact]
    public void Summary_kind_income_excludes_reimbursements_valuations_opening_balances_and_transfers()
    {
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var salary = _budget.CreateCategory("Salary", null, null, "household", false, Actor);
        var month = MonthKey(0);

        _budget.SetOpeningBalance(checking, "2000", DayIn(0), Actor);
        _budget.SetOpeningBalance(invest, "1000", DayIn(0), Actor);
        Tx(checking, "income", "300", DayIn(0), salary);

        // A reimbursement: income applied to a share charge.
        _budget.CreateTransaction("expense", "60", null, Actor, DayIn(0), null, null, null, checking, false,
            "USD", 1, null, null, Actor, new List<BudgetShareChargeInput> { new() { OwedByLabel = "Alex", Amount = 20 } });
        var charge = Assert.Single(_budget.GetSharesOverview().Open);
        _budget.CreateTransaction("income", "20", salary, Actor, DayIn(0), null, null, null, checking, false,
            "USD", 1, null, null, Actor, null, new List<BudgetSharePaymentInput> { new() { ChargeId = charge.Id, Amount = 20 } });

        _budget.CreateTransfer("100", checking, invest, DayIn(0), null, Actor);
        _budget.SetInvestmentValue(invest, "1500", DayIn(0), Actor);

        Assert.Equal(1, Count("SELECT COUNT(*) FROM BudgetTransactions WHERE Type='reimbursement'"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM BudgetTransactions WHERE Type='valuation'"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM BudgetTransactions WHERE Type='opening_balance'"));

        var income = Assert.Single(_budget.GetSummaryByCategory(month, null, null, "income"));
        Assert.Equal("Salary", income.Label);
        Assert.Equal(300, income.Total);
        var byUser = Assert.Single(_budget.GetSummaryByUser(month, null, null, "income"));
        Assert.Equal(300, byUser.Total);
        Assert.Equal(300, _budget.GetMonthSummary(month, null, null, null).TotalIncome);
    }

    // ——— HTTP ———

    private sealed class ApiHarness : IAsyncDisposable
    {
        private readonly string _dbPath;
        public ServiceProvider Services { get; }
        public WebApplication App { get; }
        public HttpClient Client { get; }
        public BudgetService Budget => Services.GetRequiredService<BudgetService>();

        private ApiHarness(string dbPath, ServiceProvider services, WebApplication app, HttpClient client)
        {
            _dbPath = dbPath;
            Services = services;
            App = app;
            Client = client;
        }

        public static async Task<ApiHarness> StartAsync()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"homebot_budget_invest_api_{Guid.NewGuid():N}.db");
            var sc = new ServiceCollection();
            sc.AddHomeBotApiTestServices(dbPath);
            var services = sc.BuildServiceProvider();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            HomeBotApiHost.AddApiCors(builder);
            builder.AddPhase3Services(
                maxRequestBodyBytes: 65536,
                mutationPermitsPerMinute: 100_000,
                authLoginPerMinute: 100_000,
                oauthConsumePerMinute: 100_000,
                oauthBrowserPerMinute: 100_000,
                authAccountWritePerMinute: 100_000,
                discordStatusPollPerMinute: 100_000,
                authRefreshPerMinute: 100_000);
            builder.WebHost.UseTestServer();
            var app = builder.Build();
            HomeBotApiHost.Configure(app, services, TestToken);
            await app.StartAsync();
            var client = app.GetTestClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestToken);
            return new ApiHarness(dbPath, services, app, client);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await App.StopAsync();
            }
            catch
            {
                // ignored
            }

            Client.Dispose();
            await App.DisposeAsync();
            await Services.DisposeAsync();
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
    }

    private static string ErrorCode(string body) => JsonDocument.Parse(body).RootElement.GetProperty("code").GetString()!;

    [Fact]
    public async Task Investment_endpoints_return_documented_shapes()
    {
        await using var h = await ApiHarness.StartAsync();
        var client = h.Client;
        var checking = h.Budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = h.Budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var groceries = h.Budget.CreateCategory("Groceries", null, null, "household", false, Actor);
        var salary = h.Budget.CreateCategory("Salary", null, null, "household", false, Actor);
        var month = MonthKey(0);

        // Real spend and income so the by-category / by-user assertions compare non-empty series.
        h.Budget.CreateTransaction("expense", "40", groceries, Actor, DayIn(0), null, null, null, checking, false,
            "USD", 1, null, null, Actor);
        h.Budget.CreateTransaction("income", "300", salary, Actor, DayIn(0), null, null, null, checking, false,
            "USD", 1, null, null, Actor);

        var xfer = await client.PostAsJsonAsync($"/api/budget/transfers?actorUserId={Actor}",
            new { amountInput = "1000", fromAccountId = checking, toAccountId = invest, transactionDate = DayIn(0) });
        Assert.Equal(HttpStatusCode.Created, xfer.StatusCode);

        var value = await client.PostAsJsonAsync($"/api/budget/accounts/{invest}/value?actorUserId={Actor}",
            new { amountInput = "1234.56", asOfDate = DayIn(0) });
        Assert.Equal(HttpStatusCode.Created, value.StatusCode);
        var body = await value.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("id").GetInt32() > 0);
        Assert.Equal(invest, body.GetProperty("accountId").GetInt32());
        Assert.Equal(234.56, body.GetProperty("delta").GetDouble());
        Assert.Equal(1234.56, body.GetProperty("balance").GetDouble());
        Assert.Equal(DayIn(0), body.GetProperty("asOfDate").GetString());

        async Task<HttpResponseMessage> PostValue(int account, object payload) =>
            await client.PostAsJsonAsync($"/api/budget/accounts/{account}/value?actorUserId={Actor}", payload);

        Assert.Equal(HttpStatusCode.BadRequest, (await PostValue(checking, new { amountInput = "10" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostValue(invest, new { amountInput = "-1" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostValue(invest, new { amountInput = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostValue(9999, new { amountInput = "10" })).StatusCode);

        // Backdated: a date earlier than the account's latest activity is a 400 validation_error.
        var backdated = await PostValue(invest, new { amountInput = "1300", asOfDate = DayIn(1) });
        Assert.Equal(HttpStatusCode.BadRequest, backdated.StatusCode);
        Assert.Equal("validation_error", ErrorCode(await backdated.Content.ReadAsStringAsync()));

        // Archived: also a 400.
        Assert.True(h.Budget.SetAccountActive(invest, false, Actor));
        var archived = await PostValue(invest, new { amountInput = "1300", asOfDate = DayIn(0) });
        Assert.Equal(HttpStatusCode.BadRequest, archived.StatusCode);
        Assert.Equal("validation_error", ErrorCode(await archived.Content.ReadAsStringAsync()));
        Assert.True(h.Budget.SetAccountActive(invest, true, Actor));

        var trend = await client.GetFromJsonAsync<JsonElement>("/api/budget/investments/trend?months=2");
        Assert.Equal(2, trend.GetArrayLength());
        var last = trend[1];
        Assert.Equal(MonthKey(0), last.GetProperty("month").GetString());
        Assert.Equal(1234.56, last.GetProperty("value").GetDouble());
        Assert.Equal(1000, last.GetProperty("contributed").GetDouble());
        Assert.Equal(0, last.GetProperty("withdrawn").GetDouble());
        Assert.Equal(234.56, last.GetProperty("gain").GetDouble());

        var summary = await client.GetFromJsonAsync<JsonElement>($"/api/budget/summary/month?month={month}");
        Assert.Equal(40, summary.GetProperty("totalExpenses").GetDouble());
        Assert.Equal(300, summary.GetProperty("totalIncome").GetDouble());
        Assert.Equal(1000, summary.GetProperty("investedThisMonth").GetDouble());
        Assert.Equal(1234.56, summary.GetProperty("investmentBalance").GetDouble());

        // kind: default is spend, income is income, anything else is a 400 on both endpoints.
        var spendSlices = await client.GetFromJsonAsync<JsonElement>($"/api/budget/summary/by-category?month={month}");
        Assert.Equal("Groceries", Assert.Single(spendSlices.EnumerateArray()).GetProperty("label").GetString());

        var incomeSlices = await client.GetFromJsonAsync<JsonElement>(
            $"/api/budget/summary/by-category?month={month}&kind=income");
        var incomeSlice = Assert.Single(incomeSlices.EnumerateArray());
        Assert.Equal("Salary", incomeSlice.GetProperty("label").GetString());
        Assert.Equal(300, incomeSlice.GetProperty("total").GetDouble());

        var byUserSpend = await client.GetFromJsonAsync<JsonElement>($"/api/budget/summary/by-user?month={month}");
        Assert.Equal(40, Assert.Single(byUserSpend.EnumerateArray()).GetProperty("total").GetDouble());
        var byUserIncome = await client.GetFromJsonAsync<JsonElement>(
            $"/api/budget/summary/by-user?month={month}&kind=income");
        Assert.Equal(300, Assert.Single(byUserIncome.EnumerateArray()).GetProperty("total").GetDouble());

        foreach (var route in new[] { "by-category", "by-user" })
        {
            var bad = await client.GetAsync($"/api/budget/summary/{route}?month={month}&kind=bogus");
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Equal("invalid_kind", ErrorCode(await bad.Content.ReadAsStringAsync()));
        }
    }

    [Fact]
    public async Task Value_post_with_an_idempotency_key_writes_once_over_http()
    {
        await using var h = await ApiHarness.StartAsync();
        var invest = h.Budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        h.Budget.SetOpeningBalance(invest, "400", DayIn(1), Actor);

        async Task<HttpResponseMessage> Send(string key)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/budget/accounts/{invest}/value?actorUserId={Actor}")
            {
                Content = JsonContent.Create(new { amountInput = "500", asOfDate = DayIn(0) })
            };
            request.Headers.Add("Idempotency-Key", key);
            return await h.Client.SendAsync(request);
        }

        var first = await Send("web-retry-1");
        var retry = await Send("web-retry-1");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var a = await first.Content.ReadFromJsonAsync<JsonElement>();
        var b = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(a.GetProperty("id").GetInt32(), b.GetProperty("id").GetInt32());
        Assert.Equal(100, b.GetProperty("delta").GetDouble());
        Assert.Equal(500, b.GetProperty("balance").GetDouble());

        var ledger = await h.Client.GetFromJsonAsync<JsonElement>($"/api/budget/transactions?month={MonthKey(0)}");
        Assert.Equal(1, ledger.GetProperty("items").EnumerateArray()
            .Count(i => i.GetProperty("type").GetString() == "valuation"));
        Assert.Equal(500, h.Budget.GetAccounts().Single(x => x.Id == invest).CurrentBalance);
    }

    [Fact]
    public async Task Spend_to_an_investment_account_is_a_400_and_unspecified_accounts_never_fall_on_one()
    {
        await using var h = await ApiHarness.StartAsync();
        Assert.True(h.Budget.SetAccountActive(1, false, Actor));
        var invest = h.Budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var checking = h.Budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        Assert.True(invest < checking);
        var client = h.Client;

        async Task<HttpResponseMessage> Post(string type, int? account) =>
            await client.PostAsJsonAsync($"/api/budget/transactions?actorUserId={Actor}", new
            {
                type,
                amountInput = "10",
                spentByUserId = Actor.ToString(),
                transactionDate = DayIn(0),
                accountId = account,
            });

        foreach (var type in new[] { "expense", "income" })
        {
            var res = await Post(type, invest);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("validation_error", ErrorCode(await res.Content.ReadAsStringAsync()));
        }

        // No account given (what the web/bot send by default): lands on the first non-investment account.
        var created = await Post("expense", null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<Dictionary<string, int>>())!["id"];
        Assert.Equal(checking, h.Budget.GetTransactionById(id)!.AccountId);
        Assert.Equal(0, h.Budget.GetAccounts().Single(a => a.Id == invest).CurrentBalance);

        // Recurring rule create and patch targeting the account: 400.
        var recurring = await client.PostAsJsonAsync($"/api/budget/recurring?actorUserId={Actor}", new
        {
            amountInput = "9.99",
            spentByUserId = Actor.ToString(),
            cadence = "monthly",
            nextRunDate = "2099-01-01",
            accountId = invest,
        });
        Assert.Equal(HttpStatusCode.BadRequest, recurring.StatusCode);

        var ok = await client.PostAsJsonAsync($"/api/budget/recurring?actorUserId={Actor}", new
        {
            amountInput = "9.99",
            spentByUserId = Actor.ToString(),
            cadence = "monthly",
            nextRunDate = "2099-01-01",
            accountId = checking,
        });
        var ruleId = (await ok.Content.ReadFromJsonAsync<Dictionary<string, int>>())!["id"];
        var patch = await client.PatchAsJsonAsync($"/api/budget/recurring/{ruleId}?actorUserId={Actor}",
            new { accountId = invest });
        Assert.Equal(HttpStatusCode.BadRequest, patch.StatusCode);

        // Moving the transaction onto the investment account: 400, nothing moves.
        var move = await client.PatchAsJsonAsync($"/api/budget/transactions/{id}?actorUserId={Actor}",
            new { accountId = invest });
        Assert.Equal(HttpStatusCode.BadRequest, move.StatusCode);
        Assert.Equal(checking, h.Budget.GetTransactionById(id)!.AccountId);

        // A transfer into it is still the supported way in.
        var xfer = await client.PostAsJsonAsync($"/api/budget/transfers?actorUserId={Actor}",
            new { amountInput = "50", fromAccountId = checking, toAccountId = invest, transactionDate = DayIn(0) });
        Assert.Equal(HttpStatusCode.Created, xfer.StatusCode);
        AssertBalanced(h.Budget, "http spend vs investment");
    }

    [Fact]
    public async Task Investment_activity_never_appears_in_envelopes_forecast_trends_tax_notifications_or_household_report()
    {
        await using var h = await ApiHarness.StartAsync();
        var checking = h.Budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var invest = h.Budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);
        var groceries = h.Budget.CreateCategory("Groceries", null, null, "household", true, Actor);
        var salary = h.Budget.CreateCategory("Salary", null, null, "household", false, Actor);
        var month = MonthKey(0);
        h.Budget.SetEnvelope(month, groceries, 200, Actor);
        h.Budget.SetOpeningBalance(checking, "5000", DayIn(1), Actor);
        h.Budget.CreateTransaction("expense", "40", groceries, Actor, DayIn(0), null, null, null, checking, false,
            "USD", 1, null, null, Actor);
        h.Budget.CreateTransaction("income", "300", salary, Actor, DayIn(0), null, null, null, checking, false,
            "USD", 1, null, null, Actor);

        var urls = new[]
        {
            $"/api/budget/envelopes?month={month}",
            $"/api/budget/forecast?month={month}",
            "/api/budget/trends?months=3",
            "/api/budget/trends?months=3&groupBy=user",
            $"/api/budget/tax-summary?year={DateTime.UtcNow.Year}",
            "/api/budget/notifications",
            "/api/budget/notifications/count",
            $"/api/household/report?month={month}",
            $"/api/budget/summary/by-category?month={month}",
            $"/api/budget/summary/by-user?month={month}",
            $"/api/budget/summary/by-category?month={month}&kind=income",
            $"/api/budget/summary/by-user?month={month}&kind=income",
        };

        async Task<string[]> Snapshot()
        {
            var results = new List<string>();
            foreach (var url in urls)
                results.Add(await h.Client.GetStringAsync(url));
            return results.ToArray();
        }

        var before = await Snapshot();
        Assert.Contains("Groceries", before[0]);
        Assert.Contains("Groceries", before[4]); // tax summary has the deductible category with a real total

        // Opening balance, contributions, a value update and a withdrawal on an investment account.
        h.Budget.SetOpeningBalance(invest, "1000", DayIn(1), Actor);
        h.Budget.CreateTransfer("500", checking, invest, DayIn(0), "invest", Actor);
        h.Budget.SetInvestmentValue(invest, "1800", DayIn(0), Actor);
        h.Budget.CreateTransfer("100", invest, checking, DayIn(0), "pull back", Actor);

        var after = await Snapshot();
        for (var i = 0; i < urls.Length; i++)
            Assert.True(before[i] == after[i], $"{urls[i]} changed after investment activity:\nbefore: {before[i]}\nafter:  {after[i]}");
        AssertBalanced(h.Budget, "report isolation");
    }

    [Fact]
    public void UpdateAccount_rejects_investment_or_currency_change_on_default_account_with_legacy_null_account_row()
    {
        Exec("INSERT INTO BudgetTransactions (Type, Amount, SpentByUserId, AccountId, TransactionDate, Currency, ExchangeRateToHome) " +
             $"VALUES ('expense', 15, {Actor}, NULL, '2026-03-01', 'USD', 1)");

        var investEx = Assert.Throws<ArgumentException>(() =>
            _budget.UpdateAccount(1, null, "investment", null, null, null, false, Actor));
        Assert.Contains("investment", investEx.Message, StringComparison.OrdinalIgnoreCase);

        var currencyEx = Assert.Throws<ArgumentException>(() =>
            _budget.UpdateAccount(1, null, null, "EUR", null, null, false, Actor));
        Assert.Contains("currency", currencyEx.Message, StringComparison.OrdinalIgnoreCase);

        Assert.True(_budget.UpdateAccount(1, "Household Renamed", null, null, null, null, false, Actor));
        Assert.Equal("Household Renamed", Assert.Single(_budget.GetAccounts(), a => a.Id == 1).Name);
    }

    [Fact]
    public void UpdateAccount_rejects_conversion_into_default_account_when_legacy_null_rows_exist()
    {
        // Account 1 is seeded as checking; convert it to investment before any transactions exist.
        Assert.True(_budget.UpdateAccount(1, null, "investment", null, null, null, false, Actor));
        var checking = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        Assert.Equal(checking, DefaultAccountId());

        // Without legacy NULL rows, converting Account 1 back to checking succeeds.
        Assert.True(_budget.UpdateAccount(1, null, "checking", null, null, null, false, Actor));
        Assert.True(_budget.UpdateAccount(1, null, "investment", null, null, null, false, Actor));

        // Once a legacy NULL-account row exists (resolved onto `checking`), converting Account 1
        // to checking would steal the default and silently reassign the legacy row.
        Exec("INSERT INTO BudgetTransactions (Type, Amount, SpentByUserId, AccountId, TransactionDate, Currency, ExchangeRateToHome) " +
             $"VALUES ('expense', 15, {Actor}, NULL, '2026-03-01', 'USD', 1)");

        var ex = Assert.Throws<ArgumentException>(() =>
            _budget.UpdateAccount(1, null, "checking", null, null, null, false, Actor));
        Assert.Equal("Cannot convert an account with existing transactions to or from an investment account.", ex.Message);
    }

    [Fact]
    public void UpdateAccount_respects_inactive_and_id1_fallback_when_converting_with_legacy_null_rows()
    {
        Assert.True(_budget.UpdateAccount(1, null, "investment", null, null, null, false, Actor));
        var acct2 = _budget.CreateAccount("Backup Checking", "checking", "USD", null, Actor);
        Assert.True(_budget.SetAccountActive(1, false, Actor));
        Assert.True(_budget.SetAccountActive(acct2, false, Actor));
        var acct3 = _budget.CreateAccount("Active Checking", "checking", "USD", null, Actor);

        Exec("INSERT INTO BudgetTransactions (Type, Amount, SpentByUserId, AccountId, TransactionDate, Currency, ExchangeRateToHome) " +
             $"VALUES ('expense', 15, {Actor}, NULL, '2026-03-01', 'USD', 1)");

        // Active Account 3 is default, so converting inactive Account 1 does not change default.
        Assert.True(_budget.UpdateAccount(1, null, "checking", null, null, null, false, Actor));
        Assert.True(_budget.UpdateAccount(1, null, "investment", null, null, null, false, Actor));

        // With Account 3 deactivated, inactive fallback resolves to Account 2; converting Account 1
        // would shift the inactive fallback default from 2 to 1.
        Assert.True(_budget.SetAccountActive(acct3, false, Actor));
        Exec("INSERT INTO BudgetTransactions (Type, Amount, SpentByUserId, AccountId, TransactionDate, Currency, ExchangeRateToHome) " +
             $"VALUES ('expense', 15, {Actor}, NULL, '2026-03-01', 'USD', 1)");
        var inactiveEx = Assert.Throws<ArgumentException>(() =>
            _budget.UpdateAccount(1, null, "checking", null, null, null, false, Actor));
        Assert.Equal("Cannot convert an account with existing transactions to or from an investment account.", inactiveEx.Message);

        // When all accounts are investment, ResolveDefaultAccountId falls back to ID 1;
        // converting Account 2 to checking would shift the default from 1 to 2.
        Exec("DELETE FROM BudgetTransactions");
        Assert.True(_budget.UpdateAccount(acct2, null, "investment", null, null, null, false, Actor));
        Assert.True(_budget.UpdateAccount(acct3, null, "investment", null, null, null, false, Actor));
        Exec("INSERT INTO BudgetTransactions (Type, Amount, SpentByUserId, AccountId, TransactionDate, Currency, ExchangeRateToHome) " +
             $"VALUES ('expense', 15, {Actor}, NULL, '2026-03-01', 'USD', 1)");
        var id1Ex = Assert.Throws<ArgumentException>(() =>
            _budget.UpdateAccount(acct2, null, "checking", null, null, null, false, Actor));
        Assert.Equal("Cannot convert an account with existing transactions to or from an investment account.", id1Ex.Message);
    }

    [Fact]
    public void UpdateAccount_rejects_tab_padded_legacy_type_conversion_when_legacy_null_rows_exist()
    {
        Exec("UPDATE BudgetAccounts SET AccountType = char(9) || 'investment' || char(9) WHERE Id = 1");
        _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        Assert.Equal(1, DefaultAccountId());

        Exec("INSERT INTO BudgetTransactions (Type, Amount, SpentByUserId, AccountId, TransactionDate, Currency, ExchangeRateToHome) " +
             $"VALUES ('expense', 15, {Actor}, NULL, '2026-03-01', 'USD', 1)");

        var ex = Assert.Throws<ArgumentException>(() =>
            _budget.UpdateAccount(1, null, "investment", null, null, null, false, Actor));
        Assert.Equal("Cannot convert an account with existing transactions to or from an investment account.", ex.Message);
    }

    [Fact]
    public void Default_account_changes_on_create_activate_archive_pin_legacy_null_rows()
    {
        var acct2 = _budget.CreateAccount("Backup Checking", "checking", "USD", null, Actor);
        Exec("UPDATE BudgetAccounts SET CurrentBalance = -15 WHERE Id = 1");
        Exec("INSERT INTO BudgetTransactions (Id, Type, Amount, SpentByUserId, AccountId, TransactionDate, Currency, ExchangeRateToHome) " +
             $"VALUES (9101, 'expense', 15, {Actor}, NULL, '2026-03-01', 'USD', 1)");

        // Deactivating Account 1 shifts default to acct2 and pins row 9101 to Account 1.
        Assert.True(_budget.SetAccountActive(1, false, Actor));
        Assert.Equal(acct2, DefaultAccountId());
        Assert.Equal(1, ScalarInt("SELECT AccountId FROM BudgetTransactions WHERE Id = 9101"));
        Assert.Equal(0, ScalarInt("SELECT COUNT(*) FROM BudgetTransactions WHERE AccountId IS NULL"));
        Assert.Equal(-15, Assert.Single(_budget.GetAccounts(activeOnly: false), a => a.Id == 1).CurrentBalance);
        Assert.Equal(0, Assert.Single(_budget.GetAccounts(activeOnly: false), a => a.Id == acct2).CurrentBalance);

        // Reactivating Account 1 shifts default back to 1 and pins a new NULL row to acct2.
        Exec("INSERT INTO BudgetTransactions (Id, Type, Amount, SpentByUserId, AccountId, TransactionDate, Currency, ExchangeRateToHome) " +
             $"VALUES (9102, 'expense', 10, {Actor}, NULL, '2026-03-01', 'USD', 1)");
        Assert.True(_budget.SetAccountActive(1, true, Actor));
        Assert.Equal(1, DefaultAccountId());
        Assert.Equal(acct2, ScalarInt("SELECT AccountId FROM BudgetTransactions WHERE Id = 9102"));
        Assert.Equal(0, ScalarInt("SELECT COUNT(*) FROM BudgetTransactions WHERE AccountId IS NULL"));
        Assert.Equal(-15, Assert.Single(_budget.GetAccounts(activeOnly: false), a => a.Id == 1).CurrentBalance);
        Assert.Equal(0, Assert.Single(_budget.GetAccounts(activeOnly: false), a => a.Id == acct2).CurrentBalance);

        // Creating a new active checking account when all existing accounts are inactive pins NULL rows to fallback 1.
        Assert.True(_budget.SetAccountActive(1, false, Actor));
        Assert.True(_budget.SetAccountActive(acct2, false, Actor));
        Assert.Equal(1, DefaultAccountId());
        Exec("INSERT INTO BudgetTransactions (Id, Type, Amount, SpentByUserId, AccountId, TransactionDate, Currency, ExchangeRateToHome) " +
             $"VALUES (9103, 'expense', 5, {Actor}, NULL, '2026-03-01', 'USD', 1)");

        var acct3 = _budget.CreateAccount("Fresh Checking", "checking", "USD", null, Actor);
        Assert.Equal(acct3, DefaultAccountId());
        Assert.Equal(1, ScalarInt("SELECT AccountId FROM BudgetTransactions WHERE Id = 9103"));
        Assert.Equal(0, ScalarInt("SELECT COUNT(*) FROM BudgetTransactions WHERE AccountId IS NULL"));
        Assert.Equal(0, Assert.Single(_budget.GetAccounts(activeOnly: false), a => a.Id == acct3).CurrentBalance);

        // Pinning rewrites ids only; no row may end up orphaned.
        Assert.Empty(_budget.ReconcileAccountBalances().OrphanedTransactionIds);
    }

    private int DefaultAccountId()
    {
        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        return BudgetAccountBalance.ResolveDefaultAccountId(conn);
    }

    private int ScalarInt(string sql)
    {
        using var conn = _services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
}
