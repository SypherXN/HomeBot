using System.Globalization;
using Microsoft.Data.Sqlite;

/// <summary>
/// Investment accounts: tracked-only accounts whose day-to-day changes are not entered. Money in or
/// out is an ordinary transfer (never spend or income); the total is refreshed now and then with a
/// dated <c>valuation</c> row holding the signed change in value. Everything here reads balances
/// through <see cref="BudgetAccountBalance.EffectsOf"/>, the definition the write paths and the
/// reconciliation report use, so the trend cannot disagree with the stored balances.
/// </summary>
public partial class BudgetService
{
    /// <summary>Upper bound for an entered value; keeps cent arithmetic exact.</summary>
    private const double MaxInvestmentValue = 1e12;

    private const string InvestmentAccountSql =
        "lower(trim(AccountType)) = '" + BudgetAccountBalance.InvestmentAccountType + "'";

    private static bool IsInvestmentType(string? accountType) =>
        (accountType ?? "").Trim().Equals(BudgetAccountBalance.InvestmentAccountType, StringComparison.OrdinalIgnoreCase);

    private static bool IsInvestmentAccount(SqliteConnection conn, SqliteTransaction? tx, int accountId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT 1 FROM BudgetAccounts WHERE Id=$id AND {InvestmentAccountSql}";
        cmd.Parameters.AddWithValue("$id", accountId);
        return cmd.ExecuteScalar() != null;
    }

    /// <summary>
    /// Investment accounts take transfers and value updates only. Expense, income and reimbursement
    /// rows are rejected here (<see cref="ArgumentException"/>, so callers answer 400 and the
    /// surrounding transaction rolls back); every other type passes.
    /// </summary>
    private static void EnsureNotInvestmentTarget(
        SqliteConnection conn, SqliteTransaction? tx, int accountId, string? type)
    {
        var t = (type ?? "").Trim();
        if (!(t.Equals("expense", StringComparison.OrdinalIgnoreCase) || IsIncomeLikeType(t)))
            return;
        if (IsInvestmentAccount(conn, tx, accountId))
            throw new ArgumentException(
                "Investment accounts only take transfers and value updates, not expenses or income.");
    }

    /// <summary>
    /// Records the account's total value as of a date. The balance moves to exactly
    /// <paramref name="totalInput"/> by inserting one <c>valuation</c> row holding the signed change
    /// (new total minus the balance read under the write lock) and applying it in the same
    /// transaction. The row is create/delete only: deleting or undoing it reverts the balance.
    /// <para>
    /// The date must not be earlier than the account's latest activity (any transaction or transfer
    /// touching it): the change is measured against today's balance, so stamping it on an older date
    /// would put money into a past month that was never there. There is no historical backfill.
    /// </para>
    /// Throws <see cref="ArgumentException"/> for a bad value/date, an inactive or non-investment
    /// account, or a backdated date, and <see cref="KeyNotFoundException"/> for an unknown account.
    /// With a <paramref name="submitKey"/> a retry returns the original result without writing again.
    /// </summary>
    public BudgetInvestmentValueResult SetInvestmentValue(
        int accountId, string totalInput, string? asOfDate, ulong actor,
        string? submitKey = null, Action<bool>? createdCallback = null)
    {
        if (!TryEvaluateAmount(totalInput, out var total))
            throw new ArgumentException("Value is not a valid number.");
        if (total < 0)
            throw new ArgumentException("Value can't be negative.");
        if (total > MaxInvestmentValue)
            throw new ArgumentException("Value is too large.");
        var date = NormalizeValuationDate(asOfDate);

        if (!IsSubmitKey(submitKey))
        {
            var result = InsertInvestmentValue(accountId, total, date, actor);
            createdCallback?.Invoke(true);
            return result;
        }

        BudgetInvestmentValueResult? fresh = null;
        var id = WithDuplicateGuard(submitKey, createdCallback, () =>
        {
            fresh = InsertInvestmentValue(accountId, total, date, actor);
            return (fresh.Id, true);
        });
        return fresh ?? LoadInvestmentValueResult(id);
    }

    private BudgetInvestmentValueResult InsertInvestmentValue(int accountId, double total, string date, ulong actor)
    {
        int id;
        decimal delta;
        double balance;
        using (var conn = _db.GetConnection())
        {
            conn.Open();
            // BEGIN IMMEDIATE: the balance we diff against is the balance the delta is applied to.
            using var tx = conn.BeginTransaction(deferred: false);

            string accountType;
            string currency;
            bool isActive;
            double current;
            using (var read = conn.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT AccountType, CurrentBalance, Currency, IsActive FROM BudgetAccounts WHERE Id=$id";
                read.Parameters.AddWithValue("$id", accountId);
                using var reader = read.ExecuteReader();
                if (!reader.Read())
                    throw new KeyNotFoundException("Account not found.");
                accountType = reader.GetString(0);
                current = reader.GetDouble(1);
                currency = reader.GetString(2);
                isActive = reader.GetInt64(3) != 0;
            }

            if (!IsInvestmentType(accountType))
                throw new ArgumentException("Value updates are only for investment accounts.");
            if (!isActive)
                throw new ArgumentException("This account is archived. Restore it before updating its value.");

            if (LatestAccountActivityDate(conn, tx, accountId) is { } latest &&
                DateTime.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture) < latest)
                throw new ArgumentException(
                    $"Value date can't be earlier than this account's latest activity ({latest:yyyy-MM-dd}).");

            delta = BudgetMoney.ToCents(total) - BudgetMoney.ToCents(current);

            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = @"
                    INSERT INTO BudgetTransactions
                    (Type, Amount, AmountInput, AccountId, SpentByUserId, Note, TransactionDate, Currency)
                    VALUES ($type, $amt, $input, $acc, $user, 'Value update', $date, $cur)";
                ins.Parameters.AddWithValue("$type", BudgetAccountBalance.ValuationType);
                ins.Parameters.AddWithValue("$amt", (double)delta);
                ins.Parameters.AddWithValue("$input", total.ToString("0.00", CultureInfo.InvariantCulture));
                ins.Parameters.AddWithValue("$acc", accountId);
                ins.Parameters.AddWithValue("$user", (long)actor);
                ins.Parameters.AddWithValue("$date", date);
                ins.Parameters.AddWithValue("$cur", currency);
                ins.ExecuteNonQuery();
            }

            id = ReadLastId(conn);
            ApplyAccountDelta(conn, tx, accountId, BudgetAccountBalance.ValuationType, (double)delta, null);

            using (var after = conn.CreateCommand())
            {
                after.Transaction = tx;
                after.CommandText = "SELECT CurrentBalance FROM BudgetAccounts WHERE Id=$id";
                after.Parameters.AddWithValue("$id", accountId);
                balance = BudgetMoney.Round(Convert.ToDouble(after.ExecuteScalar()));
            }

            AuditInTransaction(conn, tx, actor, "account", accountId, "investment_value",
                new { total, delta = (double)delta, transactionId = id, asOfDate = date });
            tx.Commit();
        }

        _undo.LogAction(actor, "create", "budget", id, "");
        return new BudgetInvestmentValueResult
        {
            Id = id,
            AccountId = accountId,
            Delta = (double)delta,
            Balance = balance,
            AsOfDate = date
        };
    }

    /// <summary>
    /// Latest date of any row touching the account (either side of a transfer), read the way the
    /// ledger reads dates. Unreadable dates are ignored.
    /// </summary>
    private static DateTime? LatestAccountActivityDate(SqliteConnection conn, SqliteTransaction tx, int accountId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT TransactionDate FROM BudgetTransactions WHERE AccountId=$id OR TransferToAccountId=$id";
        cmd.Parameters.AddWithValue("$id", accountId);
        using var reader = cmd.ExecuteReader();
        DateTime? latest = null;
        while (reader.Read())
        {
            var text = reader.GetString(0);
            DateTime parsed;
            if (text.Length >= 10 && DateTime.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var exact))
                parsed = exact;
            else if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var loose))
                parsed = loose.Date;
            else
                continue;
            if (latest is null || parsed > latest)
                latest = parsed;
        }

        return latest;
    }

    /// <summary>The result of an already-recorded value update (a retried request with the same idempotency key).</summary>
    private BudgetInvestmentValueResult LoadInvestmentValueResult(int transactionId)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT t.AccountId, t.Amount, t.TransactionDate, a.CurrentBalance
            FROM BudgetTransactions t
            JOIN BudgetAccounts a ON a.Id = t.AccountId
            WHERE t.Id=$id AND t.Type=$type";
        cmd.Parameters.AddWithValue("$id", transactionId);
        cmd.Parameters.AddWithValue("$type", BudgetAccountBalance.ValuationType);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new BudgetConflictException("This value update was already recorded and has since been removed.");
        return new BudgetInvestmentValueResult
        {
            Id = transactionId,
            AccountId = reader.GetInt32(0),
            Delta = BudgetMoney.Round(reader.GetDouble(1)),
            Balance = BudgetMoney.Round(reader.GetDouble(3)),
            AsOfDate = reader.GetString(2)
        };
    }

    private static string NormalizeValuationDate(string? asOfDate)
    {
        var today = DateTime.UtcNow.Date;
        if (string.IsNullOrWhiteSpace(asOfDate))
            return today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!DateTime.TryParseExact(asOfDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
            throw new ArgumentException("Date must be yyyy-MM-dd.");
        // One day of slack so a local "today" ahead of UTC is still accepted.
        if (parsed > today.AddDays(1))
            throw new ArgumentException("Date can't be in the future.");
        return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private enum InvestmentMovementKind
    {
        /// <summary>Money transferred into an investment account.</summary>
        TransferIn,
        /// <summary>Money transferred out of an investment account (signed negative).</summary>
        TransferOut,
        /// <summary>An opening balance: starting capital, counted as contributed, not as a gain.</summary>
        Opening,
        /// <summary>Value changes that are not money moved: valuation rows, and any income/expense booked on the account.</summary>
        Other
    }

    /// <param name="Month">yyyy-MM, or empty when the row's date cannot be read (treated as before every window).</param>
    private readonly record struct InvestmentMovement(string Month, InvestmentMovementKind Kind, decimal Delta);

    /// <summary>
    /// Every balance effect on an investment account (archived ones included, so history never
    /// disappears and a move between an archived and an active investment account stays internal),
    /// on one snapshot, plus the stored balance of the <em>active</em> investment accounts.
    /// A transfer between two investment accounts is internal: it moves no money in or out
    /// (only a fee, if the received amount differs, shows up as a value change).
    /// </summary>
    private (List<InvestmentMovement> Movements, double ActiveStoredBalance) LoadInvestmentMovements()
    {
        var movements = new List<InvestmentMovement>();
        using var conn = _db.GetConnection();
        conn.Open();
        using var tx = conn.BeginTransaction(deferred: true);

        var accountIds = new HashSet<int>();
        var activeStored = 0m;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT Id, CurrentBalance, IsActive FROM BudgetAccounts WHERE {InvestmentAccountSql}";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                accountIds.Add(reader.GetInt32(0));
                if (reader.GetInt64(2) != 0)
                    activeStored += BudgetMoney.ToCents(reader.GetDouble(1));
            }
        }

        if (accountIds.Count == 0)
            return (movements, 0);

        var defaultAccountId = BudgetAccountBalance.ResolveDefaultAccountId(conn, tx);
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
                SELECT Id, Type, Amount, AccountId, TransferToAccountId, TransferToAmount, TransactionDate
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
                var effects = BudgetAccountBalance.EffectsOf(row, defaultAccountId)
                    .Where(e => accountIds.Contains(e.AccountId))
                    .ToList();
                if (effects.Count == 0)
                    continue;

                var month = InvestmentMonthKey(reader.GetString(6));
                var type = row.Type.Trim();
                var isTransfer = type.Equals("transfer", StringComparison.OrdinalIgnoreCase);
                if (isTransfer && effects.Count == 2)
                {
                    var net = effects.Sum(e => BudgetMoney.ToCents(e.Delta));
                    if (net != 0m)
                        movements.Add(new InvestmentMovement(month, InvestmentMovementKind.Other, net));
                    continue;
                }

                foreach (var effect in effects)
                {
                    var delta = BudgetMoney.ToCents(effect.Delta);
                    var kind = isTransfer
                        ? (delta >= 0 ? InvestmentMovementKind.TransferIn : InvestmentMovementKind.TransferOut)
                        : type.Equals("opening_balance", StringComparison.OrdinalIgnoreCase)
                            ? InvestmentMovementKind.Opening
                            : InvestmentMovementKind.Other;
                    movements.Add(new InvestmentMovement(month, kind, delta));
                }
            }
        }

        return (movements, (double)activeStored);
    }

    /// <summary>yyyy-MM of a stored transaction date, the same reading <see cref="MonthContainsDate"/> uses.</summary>
    private static string InvestmentMonthKey(string transactionDate)
    {
        if (transactionDate.Length >= 7 &&
            char.IsAsciiDigit(transactionDate[0]) && char.IsAsciiDigit(transactionDate[1]) &&
            char.IsAsciiDigit(transactionDate[2]) && char.IsAsciiDigit(transactionDate[3]) &&
            transactionDate[4] == '-' &&
            char.IsAsciiDigit(transactionDate[5]) && char.IsAsciiDigit(transactionDate[6]))
            return transactionDate[..7];
        if (DateTime.TryParse(transactionDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            return dt.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        return "";
    }

    /// <summary>
    /// Month-end value of all investment accounts combined (archived included, at their last value),
    /// with what was contributed and withdrawn that month and the gain left over. Same window rules as
    /// <see cref="GetTrends"/> (1-36 months ending this month); months with no activity still get a
    /// point. The last point also folds in anything dated after this month, so its value always equals
    /// the sum of the accounts' stored balances.
    /// </summary>
    public List<BudgetInvestmentTrendPointModel> GetInvestmentTrend(int months)
    {
        months = Math.Clamp(months, 1, 36);
        var end = DateTime.UtcNow;
        var start = end.AddMonths(-months + 1);
        var first = new DateTime(start.Year, start.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var firstKey = first.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var lastKey = end.ToString("yyyy-MM", CultureInfo.InvariantCulture);

        var (movements, _) = LoadInvestmentMovements();
        var running = movements
            .Where(m => string.CompareOrdinal(m.Month, firstKey) < 0)
            .Sum(m => m.Delta);
        var byMonth = movements
            .Where(m => string.CompareOrdinal(m.Month, firstKey) >= 0)
            .GroupBy(m => m.Month)
            .ToDictionary(g => g.Key, g => g.ToList());

        var points = new List<BudgetInvestmentTrendPointModel>();
        for (var d = first; d <= end; d = d.AddMonths(1))
        {
            var key = d.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var inMonth = key == lastKey
                ? movements.Where(m => string.CompareOrdinal(m.Month, key) >= 0).ToList()
                : byMonth.TryGetValue(key, out var list) ? list : new List<InvestmentMovement>();
            var contributed = inMonth
                .Where(m => m.Kind is InvestmentMovementKind.TransferIn or InvestmentMovementKind.Opening)
                .Sum(m => m.Delta);
            var withdrawn = -inMonth.Where(m => m.Kind == InvestmentMovementKind.TransferOut).Sum(m => m.Delta);
            var change = inMonth.Sum(m => m.Delta);
            running += change;
            points.Add(new BudgetInvestmentTrendPointModel
            {
                Month = key,
                Value = (double)running,
                Contributed = (double)contributed,
                Withdrawn = (double)withdrawn,
                Gain = (double)(change - (contributed - withdrawn))
            });
        }

        return points;
    }

    /// <summary>
    /// Net transfers into investment accounts in a month, and the current value of the active
    /// investment accounts.
    /// </summary>
    private (double Invested, double Balance) GetInvestmentMonthFlow(string month)
    {
        var (movements, stored) = LoadInvestmentMovements();
        var invested = movements
            .Where(m => m.Month == month &&
                        m.Kind is InvestmentMovementKind.TransferIn or InvestmentMovementKind.TransferOut)
            .Sum(m => m.Delta);
        return ((double)invested, stored);
    }
}
