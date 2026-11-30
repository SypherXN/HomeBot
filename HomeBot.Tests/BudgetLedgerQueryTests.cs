using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

/// <summary>Ledger paging/filter parity for the SQL-backed query path.</summary>
public sealed class BudgetLedgerQueryTests : IDisposable
{
    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly DatabaseService _db;
    private readonly BudgetService _budget;
    private const ulong Actor = 500_001;

    public BudgetLedgerQueryTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_budget_ledger_{Guid.NewGuid():N}.db");
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);

        var sc = new ServiceCollection();
        sc.AddSingleton(_ => new DatabaseService(_dbPath));
        sc.AddSingleton<ConfigService>();
        sc.AddSingleton<UndoService>();
        sc.AddSingleton<BudgetService>();
        _services = sc.BuildServiceProvider();
        _db = _services.GetRequiredService<DatabaseService>();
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
    public void Pages_cover_every_row_once_and_report_edges()
    {
        SetPageSize(3);
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var ids = Enumerable.Range(1, 7)
            .Select(i => AddExpense(i.ToString(), "2026-05-10", accountId: account))
            .ToList();

        var p0 = _budget.GetTransactions(0, "2026-05");
        var p1 = _budget.GetTransactions(1, "2026-05");
        var p2 = _budget.GetTransactions(2, "2026-05");
        var p3 = _budget.GetTransactions(3, "2026-05");

        Assert.Equal(7, p0.TotalCount);
        Assert.Equal(3, p0.PageSize);
        Assert.Equal(new[] { ids[6], ids[5], ids[4] }, p0.Items.Select(t => t.Id));
        Assert.Equal(new[] { ids[3], ids[2], ids[1] }, p1.Items.Select(t => t.Id));
        Assert.Equal(new[] { ids[0] }, p2.Items.Select(t => t.Id));

        Assert.True(p0.HasNext);
        Assert.False(p0.HasPrev);
        Assert.True(p1.HasNext);
        Assert.True(p1.HasPrev);
        Assert.False(p2.HasNext);
        Assert.True(p2.HasPrev);

        Assert.Empty(p3.Items);
        Assert.False(p3.HasNext);
        Assert.True(p3.HasPrev);
    }

    [Fact]
    public void FindTransactionPage_counts_preceding_rows()
    {
        SetPageSize(3);
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var ids = Enumerable.Range(1, 7)
            .Select(i => AddExpense(i.ToString(), "2026-05-10", accountId: account))
            .ToList();

        Assert.Equal(0, _budget.FindTransactionPage(ids[6], "2026-05"));
        Assert.Equal(1, _budget.FindTransactionPage(ids[3], "2026-05"));
        Assert.Equal(2, _budget.FindTransactionPage(ids[0], "2026-05"));
        Assert.Equal(0, _budget.FindTransactionPage(999_999, "2026-05"));
        Assert.Equal(0, _budget.FindTransactionPage(ids[0], "2026-06"));
    }

    [Fact]
    public void Amount_filter_sums_splits_in_order_like_linq()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var tenCents = Enumerable.Repeat(0.1, 10)
            .Select(a => new BudgetTransactionSplitModel { Amount = a })
            .ToList();
        var drifting = AddExpense("1.00", "2026-07-01", accountId: account, splits: tenCents);
        var exact = AddExpense("1.00", "2026-07-02", accountId: account);

        // 10 x 0.1 summed sequentially is 0.9999999999999999, so >= 1 excludes it.
        var atLeastOne = _budget.GetTransactions(0, "2026-07", amountMin: 1.0);
        Assert.Equal(new[] { exact }, atLeastOne.Items.Select(t => t.Id));
        Assert.Equal(1, atLeastOne.TotalCount);
        Assert.DoesNotContain(atLeastOne.Items, t => t.Id == drifting);

        var atMost = _budget.GetTransactions(0, "2026-07", amountMax: 0.9999999999999999);
        Assert.Equal(new[] { drifting }, atMost.Items.Select(t => t.Id));
    }

    [Fact]
    public void Amount_filter_uses_split_id_order_for_floating_point()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        AddExpense("10000000000000000", "2026-07-01", accountId: account,
            splits: new List<BudgetTransactionSplitModel>
            {
                new() { Amount = 1e16 },
                new() { Amount = 1 },
                new() { Amount = 1 }
            });

        // Id order gives 1e16 + 1 + 1 == 1e16; a reversed traversal would reach 1e16 + 2.
        var atLeastOrderedPlusTwo = _budget.GetTransactions(0, "2026-07", amountMin: 10000000000000002.0);
        Assert.Empty(atLeastOrderedPlusTwo.Items);
        Assert.Equal(1, _budget.GetTransactions(0, "2026-07", amountMin: 1e16).TotalCount);
    }

    [Fact]
    public void Spender_and_category_filters_match_splits_independently()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var parent = _budget.CreateCategory("Household", null, null, "household", false, Actor);
        var split = _budget.CreateCategory("Personal", null, null, "personal", false, Actor);
        var other = Actor + 1;

        var id = AddExpense("40", "2026-06-01", categoryId: parent, accountId: account,
            splits: new List<BudgetTransactionSplitModel>
            {
                new() { CategoryId = split, SpentByUserId = other, Amount = 40 }
            });

        Assert.Equal(new[] { id }, _budget.GetTransactions(0, "2026-06", spentByUserId: other).Items.Select(t => t.Id));
        Assert.Equal(new[] { id }, _budget.GetTransactions(0, "2026-06", spentByUserId: Actor).Items.Select(t => t.Id));
        Assert.Empty(_budget.GetTransactions(0, "2026-06", spentByUserId: other + 1).Items);

        // Each filter is an independent parent-OR-split test, so this row matches both sides.
        Assert.Equal(
            new[] { id },
            _budget.GetTransactions(0, "2026-06", spentByUserId: other, categoryId: parent).Items.Select(t => t.Id));
        Assert.Empty(
            _budget.GetTransactions(0, "2026-06", spentByUserId: other, categoryId: parent + 1000).Items);
    }

    [Fact]
    public void Split_and_tag_filters_combine()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var parent = _budget.CreateCategory("Parent", null, null, "household", false, Actor);
        var split = _budget.CreateCategory("Split", null, null, "household", false, Actor);

        var tagged = AddExpense("50", "2026-08-01", categoryId: parent, accountId: account,
            splits: new List<BudgetTransactionSplitModel> { new() { CategoryId = split, Amount = 50 } },
            tags: new List<string> { "Trip" });
        var other = AddExpense("10", "2026-08-02", categoryId: parent, accountId: account,
            tags: new List<string> { "Trip" });

        Assert.Equal(new[] { tagged }, _budget.GetTransactions(0, "2026-08", categoryId: split).Items.Select(t => t.Id));
        Assert.Equal(
            new[] { other, tagged },
            _budget.GetTransactions(0, "2026-08", tag: "TRIP").Items.Select(t => t.Id));
        Assert.Equal(
            new[] { tagged },
            _budget.GetTransactions(0, "2026-08", categoryId: split, tag: "trip").Items.Select(t => t.Id));
        Assert.Empty(_budget.GetTransactions(0, "2026-08", categoryId: split, tag: "other").Items);

        var point = _budget.GetTransactionById(tagged);
        Assert.NotNull(point);
        Assert.Equal(split, Assert.Single(point!.Splits).CategoryId);
        Assert.Equal(new[] { "Trip" }, point.Tags);
    }

    [Fact]
    public void Legacy_dates_and_literal_wildcards_match_old_filters()
    {
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var legacy = AddExpense("12", "09/13/2026", accountId: account, merchant: "100% juice_bar",
            note: "Rent 50% due_soon");
        var plain = AddExpense("12", "2026-09-14", accountId: account, merchant: "plain shop");

        Assert.Equal(
            new[] { plain, legacy },
            _budget.GetTransactions(0, "2026-09").Items.Select(t => t.Id));

        // Contains() is literal: % and _ are not LIKE wildcards.
        Assert.Equal(new[] { legacy }, _budget.GetTransactions(0, "2026-09", merchant: "%").Items.Select(t => t.Id));
        Assert.Equal(new[] { legacy }, _budget.GetTransactions(0, "2026-09", merchant: "_").Items.Select(t => t.Id));
        Assert.Equal(new[] { legacy }, _budget.GetTransactions(0, "2026-09", merchant: "JUICE").Items.Select(t => t.Id));

        Assert.Equal(new[] { legacy }, _budget.GetTransactions(0, "2026-09", noteContains: "%").Items.Select(t => t.Id));
        Assert.Equal(new[] { legacy }, _budget.GetTransactions(0, "2026-09", noteContains: "_").Items.Select(t => t.Id));
        Assert.Equal(new[] { legacy }, _budget.GetTransactions(0, "2026-09", noteContains: "RENT").Items.Select(t => t.Id));
        Assert.Empty(_budget.GetTransactions(0, "2026-09", noteContains: "not there").Items);
    }

    [Fact]
    public void Payments_on_another_page_still_count_in_charge_totals()
    {
        SetPageSize(1);
        var account = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var expenseId = _budget.CreateTransaction(
            "expense", "80", null, Actor, "2026-09-10", null, null, "Dinner", account, false, "USD", 1,
            null, null, Actor,
            shareCharges: new List<BudgetShareChargeInput> { new() { OwedByLabel = "Alex", Amount = 20 } });
        var charge = Assert.Single(_budget.GetSharesOverview().Open);
        var incomeId = _budget.CreateTransaction(
            "income", "20", null, Actor, "2026-09-14", null, null, "Venmo", account, false, "USD", 1,
            null, null, Actor,
            sharePayments: new List<BudgetSharePaymentInput> { new() { ChargeId = charge.Id, Amount = 20 } });

        var page0 = Assert.Single(_budget.GetTransactions(0, "2026-09").Items);
        var expense = Assert.Single(_budget.GetTransactions(1, "2026-09").Items);

        Assert.Equal(incomeId, page0.Id);
        Assert.Equal(expenseId, expense.Id);
        Assert.NotNull(expense.ShareSummary);
        Assert.Equal(20, expense.ShareSummary!.Owed, 2);
        Assert.Equal(20, expense.ShareSummary.Received, 2);
        Assert.Equal(0, expense.ShareSummary.Remaining, 2);
        var payment = Assert.Single(expense.ShareSummary.Payments);
        Assert.Equal(incomeId, payment.IncomeTransactionId);
        Assert.Equal(expenseId, payment.ExpenseTransactionId);

        Assert.Equal(20, page0.ShareSummary!.Received, 2);
        Assert.Single(page0.ShareSummary.Payments);
    }

    private void SetPageSize(int size)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO Settings (Key, Value) VALUES ('page_size', $v)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value";
        cmd.Parameters.AddWithValue("$v", size.ToString());
        cmd.ExecuteNonQuery();
    }

    private int AddExpense(
        string amount,
        string date,
        int? categoryId = null,
        int? accountId = null,
        string? merchant = null,
        List<BudgetTransactionSplitModel>? splits = null,
        List<string>? tags = null,
        string? note = null)
    {
        return _budget.CreateTransaction(
            "expense", amount, categoryId, Actor, date, note, null, merchant, accountId, false, "USD", 1,
            splits, tags, Actor);
    }
}
