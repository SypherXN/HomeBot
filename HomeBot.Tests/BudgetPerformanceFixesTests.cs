using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

/// <summary>
/// Regression tests for batched LoadAllTransactions child hydration, single-pass
/// report/envelope aggregation, and SQLite budget transaction indexes.
/// </summary>
public sealed class BudgetPerformanceFixesTests : IDisposable
{
    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly DatabaseService _db;
    private readonly BudgetService _budget;
    private const ulong Actor = 600_001;
    private const ulong Partner = 600_002;

    public BudgetPerformanceFixesTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_budget_perf_{Guid.NewGuid():N}.db");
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
    public void Migration_017_CreatesExpectedBudgetTransactionIndexes()
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT name FROM sqlite_master
            WHERE type = 'index'
              AND name IN (
                  'IX_BudgetTransactions_AccountId',
                  'IX_BudgetTransactions_TransferToAccountId',
                  'IX_BudgetTransactionSplits_TransactionId'
              )";

        var found = new HashSet<string>(StringComparer.Ordinal);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            found.Add(reader.GetString(0));

        Assert.Contains("IX_BudgetTransactions_AccountId", found);
        Assert.Contains("IX_BudgetTransactions_TransferToAccountId", found);
        Assert.Contains("IX_BudgetTransactionSplits_TransactionId", found);
    }

    [Fact]
    public void BatchedChildrenHydration_PopulatesSplitsAndTags_InReportsAndCsv()
    {
        var accountId = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var groceries = _budget.CreateCategory("Groceries", null, null, "household", false, Actor);
        var medical = _budget.CreateCategory("Medical", null, null, "household", true, Actor);

        _budget.CreateTransaction(
            "expense", "100", null, Actor, "2026-04-10", "Split run", null, "Supermart", accountId,
            false, "USD", 1,
            new List<BudgetTransactionSplitModel>
            {
                new() { CategoryId = groceries, SpentByUserId = Actor, Amount = 60 },
                new() { CategoryId = medical, SpentByUserId = Partner, Amount = 40 }
            },
            new List<string> { "shared", "receipt" },
            Actor);

        _budget.CreateTransaction(
            "expense", "25", medical, Actor, "2026-04-12", "Pharmacy", null, "Drugstore", accountId,
            false, "USD", 1,
            null,
            new List<string> { "hsa" },
            Actor);

        var csv = _budget.ExportCsv("2026-04-01", "2026-04-30");
        Assert.Contains("shared|receipt", csv);
        Assert.Contains("hsa", csv);

        var byCategory = _budget.GetSummaryByCategory("2026-04", null, null)
            .ToDictionary(x => x.Label, x => x.Total);
        Assert.Equal(60, byCategory["Groceries"], 2);
        Assert.Equal(65, byCategory["Medical"], 2);

        var byUser = _budget.GetSummaryByUser("2026-04", null, null)
            .ToDictionary(x => x.Key, x => x.Total);
        Assert.Equal(85, byUser[Actor.ToString()], 2);
        Assert.Equal(40, byUser[Partner.ToString()], 2);

        var tax = _budget.GetTaxSummary(2026).Single(x => x.CategoryId == medical);
        Assert.Equal(65, tax.Total, 2);
    }

    [Fact]
    public void GetEnvelopes_And_Forecast_ComputeAccurateActualsAcrossMultipleEnvelopes()
    {
        var accountId = _budget.CreateAccount("Checking", "checking", "USD", null, Actor);
        var dining = _budget.CreateCategory("Dining", null, null, "household", false, Actor);
        var transit = _budget.CreateCategory("Transit", null, null, "household", false, Actor);
        var travel = _budget.CreateCategory("Travel", null, null, "household", false, Actor);

        _budget.SetEnvelope("2026-05", dining, 200, Actor);
        _budget.SetEnvelope("2026-05", transit, 100, Actor);
        _budget.SetEnvelope("2026-05", travel, 300, Actor);

        _budget.CreateTransaction(
            "expense", "75", null, Actor, "2026-05-03", null, null, "Combo", accountId,
            false, "USD", 1,
            new List<BudgetTransactionSplitModel>
            {
                new() { CategoryId = dining, SpentByUserId = Actor, Amount = 50 },
                new() { CategoryId = transit, SpentByUserId = Partner, Amount = 25 }
            },
            null,
            Actor);

        _budget.CreateTransaction(
            "expense", "30", dining, Partner, "2026-05-08", null, null, "Cafe", accountId,
            false, "USD", 1, null, null, Actor);

        var allEnvelopes = _budget.GetEnvelopes("2026-05", null)
            .ToDictionary(e => e.CategoryId);

        Assert.Equal(80, allEnvelopes[dining].ActualAmount, 2);
        Assert.Equal(120, allEnvelopes[dining].Remaining, 2);
        Assert.Equal(40.0, allEnvelopes[dining].PercentUsed, 1);

        Assert.Equal(25, allEnvelopes[transit].ActualAmount, 2);
        Assert.Equal(75, allEnvelopes[transit].Remaining, 2);

        Assert.Equal(0, allEnvelopes[travel].ActualAmount, 2);
        Assert.Equal(300, allEnvelopes[travel].Remaining, 2);

        var partnerEnvelopes = _budget.GetEnvelopes("2026-05", Partner)
            .ToDictionary(e => e.CategoryId);
        Assert.Equal(30, partnerEnvelopes[dining].ActualAmount, 2);
        Assert.Equal(25, partnerEnvelopes[transit].ActualAmount, 2);
        Assert.Equal(0, partnerEnvelopes[travel].ActualAmount, 2);

        var forecast = _budget.GetForecast("2026-05")
            .ToDictionary(f => f.CategoryId);
        Assert.Equal(80, forecast[dining].MonthToDate, 2);
        Assert.Equal(200, forecast[dining].EnvelopeTarget);
        Assert.Equal(25, forecast[transit].MonthToDate, 2);
        Assert.Equal(100, forecast[transit].EnvelopeTarget);
    }
}
