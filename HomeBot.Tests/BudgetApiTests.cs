using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

public sealed class BudgetApiTests : IDisposable
{
    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly WebApplication _app;
    private readonly HttpClient _client;
    private const string TestToken = "budget-test-token";
    private const ulong Actor = 200_001;

    public BudgetApiTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_budget_test_{Guid.NewGuid():N}.db");
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);

        var sc = new ServiceCollection();
        sc.AddHomeBotApiTestServices(_dbPath);
        _services = sc.BuildServiceProvider();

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
        _app = builder.Build();
        HomeBotApiHost.Configure(_app, _services, TestToken);
        _app.StartAsync().GetAwaiter().GetResult();
        _client = _app.GetTestClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestToken);
    }

    [Fact]
    public async Task Budget_crud_and_summaries_work()
    {
        var month = DateTime.UtcNow.ToString("yyyy-MM");

        var catRes = await _client.PostAsJsonAsync(
            $"/api/budget/categories?actorUserId={Actor}",
            new { name = "Groceries", visibility = "household" });
        Assert.Equal(HttpStatusCode.Created, catRes.StatusCode);
        var catBody = await catRes.Content.ReadFromJsonAsync<Dictionary<string, int>>();
        Assert.NotNull(catBody);
        var catId = catBody["id"];

        var txRes = await _client.PostAsJsonAsync(
            $"/api/budget/transactions?actorUserId={Actor}",
            new
            {
                type = "expense",
                amountInput = "42.50",
                categoryId = catId,
                spentByUserId = Actor.ToString(),
                transactionDate = $"{month}-15"
            });
        Assert.Equal(HttpStatusCode.Created, txRes.StatusCode);

        var sumRes = await _client.GetAsync($"/api/budget/summary/month?month={month}");
        sumRes.EnsureSuccessStatusCode();
        var sum = await sumRes.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        Assert.NotNull(sum);

        var byCat = await _client.GetAsync($"/api/budget/summary/by-category?month={month}");
        byCat.EnsureSuccessStatusCode();

        var byUser = await _client.GetAsync($"/api/budget/summary/by-user?month={month}");
        byUser.EnsureSuccessStatusCode();

        var list = await _client.GetAsync($"/api/budget/transactions?month={month}&page=0");
        list.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Merchant_suggestions_include_all_history_and_last_known_categories()
    {
        var categoryResponse = await _client.PostAsJsonAsync(
            $"/api/budget/categories?actorUserId={Actor}",
            new { name = "Groceries", visibility = "household" });
        categoryResponse.EnsureSuccessStatusCode();
        var category = await categoryResponse.Content.ReadFromJsonAsync<Dictionary<string, int>>();
        var categoryId = category!["id"];

        async Task Add(string? merchant, int? catId, string date)
        {
            var response = await _client.PostAsJsonAsync(
                $"/api/budget/transactions?actorUserId={Actor}",
                new { type = "expense", amountInput = "1", categoryId = catId,
                    spentByUserId = Actor.ToString(), transactionDate = date, merchant });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        // Older months and more than a ledger page / the former 60-name cap.
        for (var i = 0; i < 65; i++)
            await Add($"Past merchant {i}", null, "2020-01-15");
        await Add(" Costco ", categoryId, "2020-02-01");
        await Add("COSTCO", null, "2020-03-01");
        await Add(" ", null, "2020-04-01");
        await Add(null, null, "2020-05-01");

        var merchants = await _client.GetFromJsonAsync<List<BudgetMerchantModel>>("/api/budget/merchants");
        Assert.NotNull(merchants);
        Assert.Equal(66, merchants.Count);
        Assert.Equal("COSTCO", merchants[0].Merchant);
        Assert.Equal(categoryId, merchants[0].CategoryId);
        Assert.Equal("Groceries", merchants[0].CategoryName);
        Assert.Contains(merchants, m => m.Merchant == "Past merchant 0");
        Assert.Contains(merchants, m => m.Merchant == "Past merchant 64");

        _client.DefaultRequestHeaders.Authorization = null;
        var unauthorized = await _client.GetAsync("/api/budget/merchants");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
    }

    [Fact]
    public async Task Csv_import_with_a_malformed_row_returns_400_naming_the_line_and_writes_nothing()
    {
        var csv = "Id,Type,Date,Amount,Currency,Category,SpentByUserId,Merchant,Note,Tags\n"
            + "1,expense,2026-03-01,10,USD,,,Cafe,ok,\n"
            + "2,expense,2026-03-02,oops,USD,,,Cafe,bad,\n";
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(csv), "file", "import.csv");

        var res = await _client.PostAsync($"/api/budget/import.csv?actorUserId={Actor}", form);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("line 3", body);
        Assert.Contains("csv_invalid_row", body);

        var list = await _client.GetAsync($"/api/budget/transactions?actorUserId={Actor}&month=2026-03");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.DoesNotContain("Cafe", await list.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Transaction_conflict_maps_to_409_transaction_conflict()
    {
        var month = DateTime.UtcNow.ToString("yyyy-MM");
        var created = await _client.PostAsJsonAsync(
            $"/api/budget/transactions?actorUserId={Actor}",
            new
            {
                type = "expense",
                amountInput = "12",
                spentByUserId = Actor.ToString(),
                transactionDate = $"{month}-10"
            });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<Dictionary<string, int>>())!["id"];

        // Triggers that silently skip the row change make the guarded UPDATE/DELETE report zero
        // affected rows without touching the service, so the production conflict branch runs.
        using (var conn = _services.GetRequiredService<DatabaseService>().GetConnection())
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TRIGGER budget_skip_update BEFORE UPDATE ON BudgetTransactions
                BEGIN SELECT RAISE(IGNORE); END;
                CREATE TRIGGER budget_skip_delete BEFORE DELETE ON BudgetTransactions
                BEGIN SELECT RAISE(IGNORE); END;";
            cmd.ExecuteNonQuery();
        }

        using var patch = await _client.PatchAsJsonAsync(
            $"/api/budget/transactions/{id}?actorUserId={Actor}", new { note = "conflict" });
        Assert.Equal(HttpStatusCode.Conflict, patch.StatusCode);
        Assert.Equal(
            "transaction_conflict",
            (await patch.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using var delete = await _client.DeleteAsync($"/api/budget/transactions/{id}?actorUserId={Actor}");
        Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
        Assert.Equal(
            "transaction_conflict",
            (await delete.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // Each conflict rolls its transaction back, so the row is untouched.
        using (var conn = _services.GetRequiredService<DatabaseService>().GetConnection())
        {
            conn.Open();
            using var count = conn.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM BudgetTransactions WHERE Id = $id";
            count.Parameters.AddWithValue("$id", id);
            Assert.Equal(1, Convert.ToInt32(count.ExecuteScalar()));
        }
    }

    [Fact]
    public async Task Reconciliation_endpoint_is_read_only_and_a_mixed_case_type_does_not_drift()
    {
        var accounts = await _client.GetFromJsonAsync<JsonElement>("/api/budget/accounts");
        var accountId = accounts[0].GetProperty("id").GetInt32();

        var create = await _client.PostAsJsonAsync(
            $"/api/budget/transactions?actorUserId={Actor}",
            new
            {
                type = "Expense",
                amountInput = "40",
                accountId,
                spentByUserId = Actor.ToString(),
                transactionDate = "2026-03-01"
            });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var id = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        var report = await _client.GetFromJsonAsync<JsonElement>("/api/budget/accounts/reconciliation");
        Assert.True(report.GetProperty("isBalanced").GetBoolean());
        var row = report.GetProperty("accounts").EnumerateArray().Single(a => a.GetProperty("accountId").GetInt32() == accountId);
        Assert.Equal(-40, row.GetProperty("storedBalance").GetDouble());
        Assert.Equal(-40, row.GetProperty("expectedBalance").GetDouble());

        var delete = await _client.DeleteAsync($"/api/budget/transactions/{id}?actorUserId={Actor}");
        delete.EnsureSuccessStatusCode();
        var after = await _client.GetFromJsonAsync<JsonElement>("/api/budget/accounts/reconciliation");
        Assert.True(after.GetProperty("isBalanced").GetBoolean());
        var balance = (await _client.GetFromJsonAsync<JsonElement>("/api/budget/accounts"))[0].GetProperty("currentBalance").GetDouble();
        Assert.Equal(0, balance);

        // GET only: the endpoint offers no way to write.
        var post = await _client.PostAsJsonAsync("/api/budget/accounts/reconciliation", new { });
        Assert.NotEqual(HttpStatusCode.OK, post.StatusCode);
    }

    [Fact]
    public async Task Unauthenticated_reconciliation_request_is_rejected()
    {
        using var anonymous = _app.GetTestClient();
        anonymous.DefaultRequestHeaders.Authorization = null;

        var res = await anonymous.GetAsync("/api/budget/accounts/reconciliation");

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public void Schema_migrations_are_idempotent()
    {
        var path = Path.Combine(Path.GetTempPath(), $"homebot_mig_test_{Guid.NewGuid():N}.db");
        _ = new DatabaseService(path);
        _ = new DatabaseService(path);
        using (var conn = new DatabaseService(path).GetConnection())
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM SchemaMigrations";
            var count = Convert.ToInt32(cmd.ExecuteScalar());
            Assert.True(count >= 2);
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='BudgetCategories'";
            Assert.NotNull(cmd.ExecuteScalar());
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(path)) File.Delete(path);
    }

    public void Dispose()
    {
        try
        {
            _app.StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // ignored
        }

        try
        {
            _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            // ignored
        }

        _client.Dispose();
        _services.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(_dbPath))
                File.Delete(_dbPath);
        }
        catch
        {
            // ignore file lock races on Windows
        }
    }
}
