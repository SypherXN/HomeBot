using Microsoft.Data.Sqlite;

/// <summary>Applies or reverts budget account balance changes for income, expense, and transfer rows.</summary>
public static class BudgetAccountBalance
{
    /// <summary>Stored type of an investment value update (a signed change in an investment account's value).</summary>
    public const string ValuationType = "valuation";

    /// <summary>Account type that is tracked as an investment (value updates, not day-to-day spending).</summary>
    public const string InvestmentAccountType = "investment";

    /// <summary>
    /// SQL predicate for "not an investment account". Default-account resolution uses it, so a row
    /// with no account never falls onto an investment account (those take transfers and value
    /// updates only).
    /// </summary>
    internal const string NotInvestmentAccountSql =
        "lower(trim(AccountType)) <> '" + InvestmentAccountType + "'";

    public static int ResolveDefaultAccountId(SqliteConnection conn) => ResolveDefaultAccountId(conn, null);

    public static int ResolveDefaultAccountId(SqliteConnection conn, SqliteTransaction? tx)
    {
        var cmd = conn.CreateCommand();
        if (tx != null)
            cmd.Transaction = tx;
        cmd.CommandText = $"SELECT Id FROM BudgetAccounts WHERE IsActive=1 AND {NotInvestmentAccountSql} ORDER BY Id LIMIT 1";
        var v = cmd.ExecuteScalar();
        if (v == null)
        {
            cmd.CommandText = $"SELECT Id FROM BudgetAccounts WHERE {NotInvestmentAccountSql} ORDER BY Id LIMIT 1";
            v = cmd.ExecuteScalar();
        }

        return v == null ? 1 : Convert.ToInt32(v);
    }

    /// <summary>One signed movement on one account.</summary>
    public readonly record struct BalanceEffect(int AccountId, double Delta);

    /// <summary>
    /// The single definition of what a row does to account balances. Apply, revert and the
    /// reconciliation report all read it, so they cannot disagree. Deltas are cent-rounded; a row
    /// with an unknown type has no effect. A row with no account falls back to
    /// <paramref name="defaultAccountId"/>; a transfer without a destination has no effect.
    /// </summary>
    public static IEnumerable<BalanceEffect> EffectsOf(BudgetTransactionListItemModel row, int defaultAccountId)
    {
        var type = (row.Type ?? "").Trim();
        if (type.Equals("transfer", StringComparison.OrdinalIgnoreCase))
        {
            if (row.TransferToAccountId is { } to)
            {
                yield return new BalanceEffect(row.AccountId ?? defaultAccountId, -BudgetMoney.Round(row.Amount));
                yield return new BalanceEffect(to, BudgetMoney.Round(TransferReceivedAmount(row)));
            }

            yield break;
        }

        var delta = SignedAmount(type, row.Amount);
        if (delta != 0)
            yield return new BalanceEffect(row.AccountId ?? defaultAccountId, delta);
    }

    /// <summary>
    /// Signed, cent-rounded effect of one non-transfer row type (case-insensitive); 0 for unknown types.
    /// <c>valuation</c> rows (investment value updates) store their signed change in value, so they
    /// add their stored amount as-is (negative for a loss), exactly like an opening balance.
    /// </summary>
    internal static double SignedAmount(string? type, double amount)
    {
        var t = (type ?? "").Trim();
        if (t.Equals("expense", StringComparison.OrdinalIgnoreCase))
            return -BudgetMoney.Round(amount);
        if (t.Equals("income", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("reimbursement", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("opening_balance", StringComparison.OrdinalIgnoreCase) ||
            t.Equals(ValuationType, StringComparison.OrdinalIgnoreCase))
            return BudgetMoney.Round(amount);
        return 0d;
    }

    /// <summary>
    /// Applies a new row's effect. Throws <see cref="ArgumentException"/> when a target account does
    /// not exist, so the caller's transaction rolls back instead of saving a row whose money went nowhere.
    /// </summary>
    public static void ApplyTransaction(
        SqliteConnection conn,
        SqliteTransaction tx,
        BudgetTransactionListItemModel row,
        int defaultAccountId)
    {
        foreach (var effect in EffectsOf(row, defaultAccountId))
            AddToBalance(conn, tx, effect.AccountId, effect.Delta, mustExist: true);
    }

    /// <summary>
    /// Reverses a row's effect with the exact same deltas. A missing account is skipped, so a legacy
    /// row that already points at nothing can still be deleted or undone. An edit of such a row
    /// reverts tolerantly but re-applies strictly (<see cref="ApplyTransaction"/>): it is rejected
    /// unless the edit moves the row onto an account that exists.
    /// </summary>
    public static void RevertTransaction(
        SqliteConnection conn,
        SqliteTransaction tx,
        BudgetTransactionListItemModel row,
        int defaultAccountId)
    {
        foreach (var effect in EffectsOf(row, defaultAccountId))
            AddToBalance(conn, tx, effect.AccountId, -effect.Delta, mustExist: false);
    }

    /// <summary>Applies a single typed movement (used by the insert paths that already hold the row's pieces).</summary>
    internal static void ApplyTyped(
        SqliteConnection conn, SqliteTransaction tx, int accountId, string type, double amount)
    {
        var delta = type switch
        {
            "transfer_out" => -BudgetMoney.Round(amount),
            "transfer_in" => BudgetMoney.Round(amount),
            _ => SignedAmount(type, amount)
        };
        AddToBalance(conn, tx, accountId, delta, mustExist: true);
    }

    public static bool TryLoadTransaction(SqliteConnection conn, int id, out BudgetTransactionListItemModel row,
        SqliteTransaction? tx = null)
    {
        var cmd = conn.CreateCommand();
        if (tx != null)
            cmd.Transaction = tx;
        cmd.CommandText = @"
            SELECT Type, Amount, AccountId, TransferToAccountId, TransferToAmount
            FROM BudgetTransactions
            WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            row = null!;
            return false;
        }

        row = new BudgetTransactionListItemModel
        {
            Id = id,
            Type = reader.GetString(0),
            Amount = reader.GetDouble(1),
            AccountId = reader.IsDBNull(2) ? null : reader.GetInt32(2),
            TransferToAccountId = reader.IsDBNull(3) ? null : reader.GetInt32(3),
            TransferToAmount = reader.IsDBNull(4) ? null : reader.GetDouble(4)
        };
        return true;
    }

    /// <summary>Money that lands in the destination account (gift-card bonus, transfer fee, or the same as sent).</summary>
    public static double TransferReceivedAmount(BudgetTransactionListItemModel row) =>
        TransferReceivedAmount(row.Amount, row.TransferToAmount);

    public static double TransferReceivedAmount(double amount, double? transferToAmount)
    {
        if (transferToAmount is double to && to > 0.0001)
            return to;
        return amount;
    }

    /// <summary>
    /// Weighted cost basis for accounts funded via gift-card-style transfers (paid less than credited).
    /// Expenses from those accounts count at paid/credited rate in budget reports.
    /// </summary>
    public static Dictionary<int, double> BuildAccountCostFactors(IEnumerable<BudgetTransactionListItemModel> transactions)
    {
        const double epsilon = 0.0001;
        var paid = new Dictionary<int, double>();
        var credited = new Dictionary<int, double>();
        foreach (var t in transactions)
        {
            if (!string.Equals(t.Type, "transfer", StringComparison.OrdinalIgnoreCase))
                continue;
            if (t.TransferToAccountId is not int to)
                continue;
            paid[to] = paid.GetValueOrDefault(to) + t.Amount;
            credited[to] = credited.GetValueOrDefault(to) + TransferReceivedAmount(t);
        }

        var factors = new Dictionary<int, double>();
        foreach (var (accountId, credit) in credited)
        {
            if (credit <= epsilon)
                continue;
            var p = paid.GetValueOrDefault(accountId);
            if (p <= epsilon || credit <= p + epsilon)
                continue;
            factors[accountId] = p / credit;
        }

        return factors;
    }

    public static double ApplyExpenseCostFactor(
        string type,
        int? accountId,
        double homeAmount,
        IReadOnlyDictionary<int, double> factors)
    {
        if (!string.Equals(type, "expense", StringComparison.OrdinalIgnoreCase))
            return homeAmount;
        if (accountId is not int aid || !factors.TryGetValue(aid, out var factor))
            return homeAmount;
        return homeAmount * factor;
    }

    /// <summary>
    /// Adds a cent-rounded delta and re-rounds the running balance to cents, so the stored balance
    /// never carries binary float noise from repeated adds and reverts.
    /// </summary>
    private static void AddToBalance(
        SqliteConnection conn, SqliteTransaction tx, int accountId, double delta, bool mustExist)
    {
        if (delta == 0) return;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE BudgetAccounts SET CurrentBalance = ROUND(CurrentBalance + $d, 2) WHERE Id=$id";
        cmd.Parameters.AddWithValue("$d", delta);
        cmd.Parameters.AddWithValue("$id", accountId);
        if (cmd.ExecuteNonQuery() == 0 && mustExist)
            throw new ArgumentException($"Account {accountId} does not exist.");
    }
}
