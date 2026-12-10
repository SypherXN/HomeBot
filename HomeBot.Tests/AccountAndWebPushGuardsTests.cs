using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

public sealed class AccountAndWebPushGuardsTests : IDisposable
{
    private const ulong Actor = 840_001;

    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly DatabaseService _db;
    private readonly BudgetService _budget;

    public AccountAndWebPushGuardsTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_guards_{Guid.NewGuid():N}.db");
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
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }
        catch
        {
            // best-effort
        }
    }

    [Fact]
    public void UpdateAccount_AllowsTypeAndCurrencyChange_WhenZeroTransactions()
    {
        var id = _budget.CreateAccount("Empty Account", "checking", "USD", null, Actor);

        Assert.True(_budget.UpdateAccount(id, null, "investment", "EUR", null, null, false, Actor));
        var updated = Assert.Single(_budget.GetAccounts(activeOnly: false), a => a.Id == id);
        Assert.Equal("investment", updated.AccountType);
        Assert.Equal("EUR", updated.Currency);

        Assert.True(_budget.UpdateAccount(id, null, "savings", "GBP", null, null, false, Actor));
        var reverted = Assert.Single(_budget.GetAccounts(activeOnly: false), a => a.Id == id);
        Assert.Equal("savings", reverted.AccountType);
        Assert.Equal("GBP", reverted.Currency);
    }

    [Fact]
    public void UpdateAccount_RejectsInvestmentConversionAndCurrencyChange_WhenDirectTransactionExists()
    {
        var id = _budget.CreateAccount("Daily Checking", "checking", "USD", null, Actor);
        _budget.CreateTransaction("expense", "25.00", null, Actor, "2026-01-10", "Coffee", null, null,
            id, false, "USD", 1, null, null, Actor);

        Assert.Throws<ArgumentException>(() =>
            _budget.UpdateAccount(id, null, "investment", null, null, null, false, Actor));
        Assert.Throws<ArgumentException>(() =>
            _budget.UpdateAccount(id, null, null, "EUR", null, null, false, Actor));

        // Benign edits (rename, credit limit, color, non-investment type, same currency) remain allowed.
        Assert.True(_budget.UpdateAccount(id, "Renamed Checking", "savings", "USD", 1500, "#336699", true, Actor));
        var account = Assert.Single(_budget.GetAccounts(activeOnly: false), a => a.Id == id);
        Assert.Equal("Renamed Checking", account.Name);
        Assert.Equal("savings", account.AccountType);
        Assert.Equal("USD", account.Currency);
        Assert.Equal(1500, account.CreditLimit);
        Assert.Equal("#336699", account.Color);
    }

    [Fact]
    public void UpdateAccount_RejectsInvestmentConversionAndCurrencyChange_WhenTransferToAccountExists()
    {
        var checkingId = _budget.CreateAccount("Main Checking", "checking", "USD", null, Actor);
        var investId = _budget.CreateAccount("Brokerage", "investment", "USD", null, Actor);

        _budget.CreateTransfer("100.00", checkingId, investId, "2026-01-15", "Contribution", Actor);

        Assert.Throws<ArgumentException>(() =>
            _budget.UpdateAccount(investId, null, "checking", null, null, null, false, Actor));
        Assert.Throws<ArgumentException>(() =>
            _budget.UpdateAccount(investId, null, null, "CAD", null, null, false, Actor));

        Assert.True(_budget.UpdateAccount(investId, "Retirement", null, null, null, null, false, Actor));
        var account = Assert.Single(_budget.GetAccounts(activeOnly: false), a => a.Id == investId);
        Assert.Equal("Retirement", account.Name);
        Assert.Equal("investment", account.AccountType);
    }

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc")]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/xyz")]
    public void ValidatePushEndpoint_AcceptsValidPublicHttpsEndpoints(string endpoint)
    {
        WebPushService.ValidatePushEndpoint(
            endpoint,
            _ => new[] { IPAddress.Parse("142.250.80.10") });
    }

    [Theory]
    [InlineData("http://fcm.googleapis.com/fcm/send/abc")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://localhost/push")]
    [InlineData("https://sub.localhost/push")]
    [InlineData("https://printer.local/push")]
    [InlineData("https://metadata.internal/push")]
    [InlineData("https://127.0.0.1/push")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://10.0.0.1/push")]
    [InlineData("https://172.16.0.1/push")]
    [InlineData("https://192.168.1.1/push")]
    [InlineData("https://100.64.0.1/push")]
    [InlineData("https://0.0.0.0/push")]
    [InlineData("https://224.0.0.1/push")]
    [InlineData("https://[::]/push")]
    [InlineData("https://[::1]/push")]
    [InlineData("https://[::ffff:127.0.0.1]/push")]
    [InlineData("https://[::ffff:10.0.0.1]/push")]
    [InlineData("https://[fc00::1]/push")]
    [InlineData("https://[fe80::1]/push")]
    [InlineData("https://user:pass@example.com/push")]
    public void ValidatePushEndpoint_RejectsUnsafeUrlsAndIpLiterals(string endpoint)
    {
        Assert.Throws<ArgumentException>(() =>
            WebPushService.ValidatePushEndpoint(
                endpoint,
                _ => new[] { IPAddress.Parse("142.250.80.10") }));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("192.168.1.1")]
    [InlineData("100.64.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("fc00::1")]
    public void ValidatePushEndpoint_RejectsPrivateDnsResolvedIps(string resolvedIp)
    {
        Assert.Throws<ArgumentException>(() =>
            WebPushService.ValidatePushEndpoint(
                "https://push.example.com/v1/abc",
                _ => new[] { IPAddress.Parse(resolvedIp) }));
    }

    [Fact]
    public async Task SaveSubscription_RejectsInvalidEndpoint_And_TryNotifyUserAsync_SkipsStoredInvalidEndpoint()
    {
        var push = new WebPushService(_db, _ => new[] { IPAddress.Parse("142.250.80.10") });

        Assert.Throws<ArgumentException>(() => push.SaveSubscription(Actor, new PushSubscriptionRequest
        {
            Endpoint = "https://127.0.0.1/push",
            Keys = new PushSubscriptionKeys { P256dh = "p256dh-key", Auth = "auth-key" }
        }));

        using (var conn = _db.GetConnection())
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO PushSubscriptions (DiscordUserId, Endpoint, P256dh, Auth)
                VALUES ($d, $e, $p, $a)";
            cmd.Parameters.AddWithValue("$d", Actor.ToString());
            cmd.Parameters.AddWithValue("$e", "http://169.254.169.254/latest/meta-data");
            cmd.Parameters.AddWithValue("$p", "p256dh-key");
            cmd.Parameters.AddWithValue("$a", "auth-key");
            cmd.ExecuteNonQuery();
        }

        var prevPub = Environment.GetEnvironmentVariable("HOMEBOT_VAPID_PUBLIC_KEY");
        var prevPriv = Environment.GetEnvironmentVariable("HOMEBOT_VAPID_PRIVATE_KEY");
        try
        {
            Environment.SetEnvironmentVariable("HOMEBOT_VAPID_PUBLIC_KEY", "test-public-key");
            Environment.SetEnvironmentVariable("HOMEBOT_VAPID_PRIVATE_KEY", "test-private-key");

            await push.TryNotifyUserAsync(Actor, "Test", "Body");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOMEBOT_VAPID_PUBLIC_KEY", prevPub);
            Environment.SetEnvironmentVariable("HOMEBOT_VAPID_PRIVATE_KEY", prevPriv);
        }
    }
}
