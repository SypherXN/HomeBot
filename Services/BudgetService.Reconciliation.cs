public sealed class BudgetAccountReconciliationModel
{
    public int AccountId { get; set; }
    public string Name { get; set; } = "";
    public string Currency { get; set; } = "USD";
    public bool IsActive { get; set; } = true;
    /// <summary>BudgetAccounts.CurrentBalance as stored.</summary>
    public double StoredBalance { get; set; }
    /// <summary>Sum of every transaction's effect on this account (opening balance included).</summary>
    public double ExpectedBalance { get; set; }
    /// <summary>Stored minus expected, in cents. Anything other than 0 means the balance has drifted.</summary>
    public double Drift { get; set; }
    public bool IsBalanced { get; set; }
    /// <summary>Rows that move money in or out of this account.</summary>
    public int TransactionCount { get; set; }
    /// <summary>
    /// Rows on this account whose currency differs from the account's. Balances use the raw
    /// amount (no conversion), so a non-zero count is worth a manual look.
    /// </summary>
    public int CurrencyMismatchCount { get; set; }
}

public sealed class BudgetBalanceReconciliationModel
{
    public string CheckedAt { get; set; } = "";
    public bool IsBalanced { get; set; }
    public int DriftedAccountCount { get; set; }
    /// <summary>Transactions whose effect points at an account that does not exist (money that went nowhere).</summary>
    public List<int> OrphanedTransactionIds { get; set; } = new();
    public List<BudgetAccountReconciliationModel> Accounts { get; set; } = new();
}

public partial class BudgetService
{
    /// <summary>Half a cent: stored balances are cents, so any gap at or above this is real drift.</summary>
    private const decimal ReconcileTolerance = 0.005m;

    /// <summary>
    /// Read-only check that every account's stored balance equals the sum of its transactions.
    /// Uses <see cref="BudgetAccountBalance.EffectsOf"/>, the same definition the write paths apply,
    /// on one snapshot. It never changes data; deciding what to do about drift is a human call.
    /// </summary>
    public BudgetBalanceReconciliationModel ReconcileAccountBalances()
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var tx = conn.BeginTransaction(deferred: true);
        // Resolved on the same snapshot as the accounts and rows below.
        var defaultAccountId = BudgetAccountBalance.ResolveDefaultAccountId(conn, tx);

        var accounts = new List<BudgetAccountReconciliationModel>();
        var stored = new Dictionary<int, decimal>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT Id, Name, Currency, IsActive, CurrentBalance FROM BudgetAccounts ORDER BY SortOrder, Id";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var balance = reader.GetDouble(4);
                var model = new BudgetAccountReconciliationModel
                {
                    AccountId = reader.GetInt32(0),
                    Name = reader.GetString(1),
                    Currency = reader.GetString(2),
                    IsActive = reader.GetInt64(3) != 0,
                    StoredBalance = BudgetMoney.Round(balance)
                };
                accounts.Add(model);
                stored[model.AccountId] = (decimal)balance;
            }
        }

        var expected = accounts.ToDictionary(a => a.AccountId, _ => 0m);
        var byId = accounts.ToDictionary(a => a.AccountId);
        var orphans = new SortedSet<int>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
                SELECT Id, Type, Amount, AccountId, TransferToAccountId, TransferToAmount, Currency
                FROM BudgetTransactions";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var row = new BudgetTransactionListItemModel
                {
                    Id = reader.GetInt32(0),
                    Type = reader.GetString(1),
                    Amount = reader.GetDouble(2),
                    AccountId = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    TransferToAccountId = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    TransferToAmount = reader.IsDBNull(5) ? null : reader.GetDouble(5)
                };
                var currency = reader.GetString(6);
                var isTransfer = row.Type.Trim().Equals("transfer", StringComparison.OrdinalIgnoreCase);

                foreach (var effect in BudgetAccountBalance.EffectsOf(row, defaultAccountId))
                {
                    if (!byId.TryGetValue(effect.AccountId, out var account))
                    {
                        orphans.Add(row.Id);
                        continue;
                    }

                    expected[effect.AccountId] += (decimal)effect.Delta;
                    account.TransactionCount++;
                    if (!isTransfer && !string.Equals(currency, account.Currency, StringComparison.OrdinalIgnoreCase))
                        account.CurrencyMismatchCount++;
                }
            }
        }

        var drifted = 0;
        foreach (var account in accounts)
        {
            var exp = expected[account.AccountId];
            // Compare in whole cents: older rows may carry sub-cent amounts or float noise in the
            // stored balance, which is not drift unless it moves the balance by a cent.
            var gap = BudgetMoney.ToCents((double)stored[account.AccountId]) - exp;
            account.ExpectedBalance = BudgetMoney.Round((double)exp);
            account.IsBalanced = Math.Abs(gap) < ReconcileTolerance;
            account.Drift = account.IsBalanced ? 0 : BudgetMoney.Round((double)gap);
            if (!account.IsBalanced)
                drifted++;
        }

        return new BudgetBalanceReconciliationModel
        {
            CheckedAt = DateTime.UtcNow.ToString("o"),
            IsBalanced = drifted == 0 && orphans.Count == 0,
            DriftedAccountCount = drifted,
            OrphanedTransactionIds = orphans.ToList(),
            Accounts = accounts
        };
    }
}
