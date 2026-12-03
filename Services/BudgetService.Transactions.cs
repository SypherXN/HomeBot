using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

public partial class BudgetService
{
    /// <summary>Distinct merchants across all history, newest first, with their last known category.</summary>
    public List<BudgetMerchantModel> GetMerchants()
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT t.Merchant, c.Id, c.Name
            FROM BudgetTransactions t
            LEFT JOIN BudgetCategories c ON c.Id = t.CategoryId
            WHERE t.Merchant IS NOT NULL
            ORDER BY t.TransactionDate DESC, t.Id DESC";
        using var reader = cmd.ExecuteReader();
        var merchants = new Dictionary<string, BudgetMerchantModel>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var name = reader.GetString(0).Trim();
            if (name.Length == 0) continue;
            if (!merchants.TryGetValue(name, out var merchant))
            {
                merchant = new BudgetMerchantModel { Merchant = name };
                merchants.Add(name, merchant);
            }
            if (merchant.CategoryId == null && !reader.IsDBNull(1))
            {
                merchant.CategoryId = reader.GetInt32(1);
                merchant.CategoryName = reader.GetString(2);
            }
        }
        return merchants.Values.ToList();
    }

    public PagedResult<BudgetTransactionListItemModel> GetTransactions(
        int page = 0,
        string? month = null,
        ulong? spentByUserId = null,
        int? categoryId = null,
        string? scope = null,
        string? merchant = null,
        string? noteContains = null,
        double? amountMin = null,
        double? amountMax = null,
        string? tag = null,
        int? accountId = null)
    {
        var m = NormalizeMonth(month);
        _ = scope;

        using var conn = _db.GetConnection();
        conn.Open();
        RegisterLedgerFunctions(conn);

        // One deferred read transaction: page size, count, page rows, children and share
        // summaries all come from the same snapshot.
        using var tx = conn.BeginTransaction(deferred: true);

        var filter = BuildTransactionFilter(
            m, spentByUserId, categoryId, merchant, noteContains, amountMin, amountMax, tag, accountId);

        var total = CountTransactions(conn, tx, filter);
        var pageSize = GetPageSize(conn, tx);
        var items = LoadTransactionPage(conn, tx, filter, pageSize, page * pageSize);
        HydrateTransactionChildren(conn, tx, items);
        AttachShareSummariesScoped(conn, tx, items);

        return new PagedResult<BudgetTransactionListItemModel>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = total,
            HasNext = total > (page + 1) * pageSize,
            HasPrev = page > 0
        };
    }

    /// <summary>Zero-based ledger page for a transaction in its month (default filters).</summary>
    public int FindTransactionPage(int transactionId, string? month = null)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        RegisterLedgerFunctions(conn);
        using var tx = conn.BeginTransaction(deferred: true);

        var row = LoadTransactionRow(conn, tx, transactionId);
        if (row == null) return 0;
        var m = NormalizeMonth(month ?? row.TransactionDate);
        if (!MonthContainsDate(m, row.TransactionDate)) return 0;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            SELECT COUNT(*)
            FROM BudgetTransactions t
            WHERE budget_month_contains(t.TransactionDate, $month)
              AND (t.TransactionDate COLLATE budget_culture > $date
                   OR (t.TransactionDate COLLATE budget_culture = $date AND t.Id > $id))";
        cmd.Parameters.AddWithValue("$month", m);
        cmd.Parameters.AddWithValue("$date", row.TransactionDate);
        cmd.Parameters.AddWithValue("$id", transactionId);
        var preceding = Convert.ToInt32(cmd.ExecuteScalar());
        var pageSize = GetPageSize(conn, tx);
        return preceding / pageSize;
    }

    private sealed record TransactionFilter(string WhereSql, List<(string Name, object Value)> Parameters);

    /// <summary>
    /// Split amounts win over the parent amount; aggregate input is explicitly split-id ordered
    /// to match the order LINQ Sum uses when it loads splits.
    /// </summary>
    private const string EffectiveAmountSql = @"
        CASE WHEN EXISTS (SELECT 1 FROM BudgetTransactionSplits s WHERE s.TransactionId = t.Id)
             THEN (SELECT budget_seq_sum(s.Amount ORDER BY s.Id) FROM BudgetTransactionSplits s WHERE s.TransactionId = t.Id)
             ELSE t.Amount END";

    private const string TransactionSelectSql = @"
            SELECT t.Id, t.Type, t.Amount, t.AmountInput, t.CategoryId, t.SpentByUserId, t.AccountId,
                   t.TransferToAccountId, t.Note, t.ReceiptUrl, t.Merchant, t.TransactionDate, t.ClearedAt, t.IsPending,
                   t.Currency, t.ExchangeRateToHome,
                   c.Name, t.TransferToAmount
            FROM BudgetTransactions t
            LEFT JOIN BudgetCategories c ON c.Id = t.CategoryId";

    /// <summary>
    /// Connection-local helpers so year-month/date and case-insensitive matching keep the
    /// exact semantics of the old in-memory LINQ filters.
    /// </summary>
    private void RegisterLedgerFunctions(SqliteConnection conn)
    {
        conn.CreateFunction("budget_month_contains",
            (string? transactionDate, string? month) =>
                transactionDate != null && month != null && MonthContainsDate(month, transactionDate),
            isDeterministic: true);
        conn.CreateFunction("budget_ordinal_icontains",
            (string? haystack, string? needle) =>
                haystack != null && needle != null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase),
            isDeterministic: true);
        conn.CreateFunction("budget_ordinal_iequals",
            (string? left, string? right) =>
                left != null && right != null && left.Equals(right, StringComparison.OrdinalIgnoreCase),
            isDeterministic: true);
        // Sequential double addition, matching Enumerable.Sum (no compensation, no rounding).
        conn.CreateAggregate("budget_seq_sum", 0.0, (double acc, double value) => acc + value, isDeterministic: true);
        // .NET OrderBy on strings uses the current culture; keep that ordering for paging and rank.
        conn.CreateCollation("budget_culture", (x, y) => string.Compare(x, y, StringComparison.CurrentCulture));
    }

    private static TransactionFilter BuildTransactionFilter(
        string month,
        ulong? spentByUserId,
        int? categoryId,
        string? merchant,
        string? noteContains,
        double? amountMin,
        double? amountMax,
        string? tag,
        int? accountId)
    {
        var where = new List<string> { "budget_month_contains(t.TransactionDate, $month)" };
        var parameters = new List<(string, object)> { ("$month", month) };

        if (spentByUserId.HasValue && spentByUserId.Value != 0)
        {
            where.Add("(t.SpentByUserId = $user OR EXISTS (SELECT 1 FROM BudgetTransactionSplits s WHERE s.TransactionId = t.Id AND s.SpentByUserId = $user))");
            parameters.Add(("$user", (long)spentByUserId.Value));
        }

        if (categoryId.HasValue)
        {
            where.Add("(t.CategoryId = $categoryId OR EXISTS (SELECT 1 FROM BudgetTransactionSplits s WHERE s.TransactionId = t.Id AND s.CategoryId = $categoryId))");
            parameters.Add(("$categoryId", categoryId.Value));
        }

        if (!string.IsNullOrWhiteSpace(merchant))
        {
            where.Add("budget_ordinal_icontains(t.Merchant, $merchant)");
            parameters.Add(("$merchant", merchant));
        }

        if (!string.IsNullOrWhiteSpace(noteContains))
        {
            where.Add("budget_ordinal_icontains(t.Note, $noteContains)");
            parameters.Add(("$noteContains", noteContains));
        }

        if (amountMin.HasValue)
        {
            where.Add($"{EffectiveAmountSql} >= $amountMin");
            parameters.Add(("$amountMin", amountMin.Value));
        }

        if (amountMax.HasValue)
        {
            where.Add($"{EffectiveAmountSql} <= $amountMax");
            parameters.Add(("$amountMax", amountMax.Value));
        }

        if (!string.IsNullOrWhiteSpace(tag))
        {
            where.Add(@"
                EXISTS (SELECT 1
                        FROM BudgetTransactionTags tt
                        JOIN BudgetTags tg ON tg.Id = tt.TagId
                        WHERE tt.TransactionId = t.Id AND budget_ordinal_iequals(tg.Name, $tag))");
            parameters.Add(("$tag", tag));
        }

        if (accountId.HasValue)
        {
            where.Add("(t.AccountId = $accountId OR t.TransferToAccountId = $accountId)");
            parameters.Add(("$accountId", accountId.Value));
        }

        return new TransactionFilter(string.Join(" AND ", where), parameters);
    }

    private static int CountTransactions(SqliteConnection conn, SqliteTransaction tx, TransactionFilter filter)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT COUNT(*) FROM BudgetTransactions t WHERE {filter.WhereSql}";
        BindFilterParameters(cmd, filter);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static List<BudgetTransactionListItemModel> LoadTransactionPage(
        SqliteConnection conn, SqliteTransaction tx, TransactionFilter filter, int pageSize, int offset)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $@"
            {TransactionSelectSql}
            WHERE {filter.WhereSql}
            ORDER BY t.TransactionDate COLLATE budget_culture DESC, t.Id DESC
            LIMIT $page_size OFFSET $offset";
        BindFilterParameters(cmd, filter);
        cmd.Parameters.AddWithValue("$page_size", pageSize);
        cmd.Parameters.AddWithValue("$offset", offset);

        var list = new List<BudgetTransactionListItemModel>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadTransaction(reader));
        return list;
    }

    private static void BindFilterParameters(SqliteCommand cmd, TransactionFilter filter)
    {
        foreach (var (name, value) in filter.Parameters)
            cmd.Parameters.AddWithValue(name, value);
    }

    private static BudgetTransactionListItemModel ReadTransaction(SqliteDataReader reader)
    {
        var spentBy = (ulong)reader.GetInt64(5);
        return new BudgetTransactionListItemModel
        {
            Id = reader.GetInt32(0),
            Type = reader.GetString(1),
            Amount = reader.GetDouble(2),
            AmountInput = reader.IsDBNull(3) ? null : reader.GetString(3),
            CategoryId = reader.IsDBNull(4) ? null : reader.GetInt32(4),
            SpentByUserId = spentBy,
            SpentByMemberLabel = HouseholdIdentity.MemberLabel(spentBy),
            AccountId = reader.IsDBNull(6) ? null : reader.GetInt32(6),
            TransferToAccountId = reader.IsDBNull(7) ? null : reader.GetInt32(7),
            Note = reader.IsDBNull(8) ? null : reader.GetString(8),
            ReceiptUrl = reader.IsDBNull(9) ? null : reader.GetString(9),
            Merchant = reader.IsDBNull(10) ? null : reader.GetString(10),
            TransactionDate = reader.GetString(11),
            ClearedAt = reader.IsDBNull(12) ? null : reader.GetString(12),
            IsPending = reader.GetInt64(13) != 0,
            Currency = reader.GetString(14),
            ExchangeRateToHome = reader.GetDouble(15),
            CategoryName = reader.IsDBNull(16) ? null : reader.GetString(16),
            TransferToAmount = reader.IsDBNull(17) ? null : reader.GetDouble(17)
        };
    }

    private static BudgetTransactionListItemModel? LoadTransactionRow(
        SqliteConnection conn, SqliteTransaction? tx, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = TransactionSelectSql + " WHERE t.Id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadTransaction(reader) : null;
    }

    /// <summary>Page-only child hydration: two batched queries instead of two per row.</summary>
    private static void HydrateTransactionChildren(
        SqliteConnection conn, SqliteTransaction? tx, List<BudgetTransactionListItemModel> list)
    {
        if (list.Count == 0)
            return;

        var ids = list.Select(t => t.Id).ToList();
        var byId = list.ToDictionary(t => t.Id);
        var idList = string.Join(",", Enumerable.Range(0, ids.Count).Select(i => $"$id{i}"));

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $@"
                SELECT TransactionId, Id, CategoryId, SpentByUserId, Amount
                FROM BudgetTransactionSplits
                WHERE TransactionId IN ({idList})
                ORDER BY Id";
            BindIds(cmd, ids);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!byId.TryGetValue(reader.GetInt32(0), out var t)) continue;
                t.Splits.Add(new BudgetTransactionSplitModel
                {
                    Id = reader.GetInt32(1),
                    CategoryId = reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    SpentByUserId = reader.IsDBNull(3) ? null : (ulong)reader.GetInt64(3),
                    Amount = reader.GetDouble(4)
                });
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $@"
                SELECT tt.TransactionId, tg.Name
                FROM BudgetTransactionTags tt
                JOIN BudgetTags tg ON tg.Id = tt.TagId
                WHERE tt.TransactionId IN ({idList})
                ORDER BY tt.TransactionId, tt.TagId";
            BindIds(cmd, ids);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (byId.TryGetValue(reader.GetInt32(0), out var t))
                    t.Tags.Add(reader.GetString(1));
            }
        }
    }

    private static void BindIds(SqliteCommand cmd, List<int> ids)
    {
        for (var i = 0; i < ids.Count; i++)
            cmd.Parameters.AddWithValue($"$id{i}", ids[i]);
    }

    /// <summary>Identical web submits with no idempotency key (a double click on an older page) collapse for this long.</summary>
    private const int AccidentalDuplicateSeconds = 8;

    private readonly object _recentDuplicateGate = new();
    private readonly ConcurrentDictionary<string, (int Id, long Ticks)> _submitResults = new();
    private readonly ConcurrentDictionary<string, (int Id, long Ticks)> _recentCreates = new();

    private static bool IsSubmitKey(string? submitKey)
    {
        if (string.IsNullOrWhiteSpace(submitKey)) return false;
        var key = submitKey.Trim();
        return key.Length is > 0 and <= 80 && !key.Contains('\n') && !key.Contains('\r');
    }

    private bool TryRecentSubmit(string submitKey, out int id)
    {
        if (_submitResults.TryGetValue(submitKey, out var hit) &&
            DateTime.UtcNow.Ticks - hit.Ticks <= TimeSpan.FromHours(1).Ticks)
        {
            id = hit.Id;
            return true;
        }

        id = 0;
        return false;
    }

    private void RememberSubmit(string submitKey, int id)
    {
        var now = DateTime.UtcNow.Ticks;
        _submitResults[submitKey] = (id, now);
        if (_submitResults.Count <= 256) return;
        foreach (var entry in _submitResults)
        {
            if (now - entry.Value.Ticks > TimeSpan.FromHours(1).Ticks)
                _submitResults.TryRemove(entry.Key, out _);
        }
    }

    /// <summary>One insert per idempotency key. A retry after the response was lost returns the same id.</summary>
    private int WithDuplicateGuard(string? submitKey, Action<bool>? createdCallback, Func<(int Id, bool Created)> insert)
    {
        var key = IsSubmitKey(submitKey) ? submitKey!.Trim() : null;
        if (key != null && TryRecentSubmit(key, out var existing))
        {
            createdCallback?.Invoke(false);
            return existing;
        }

        lock (_recentDuplicateGate)
        {
            if (key != null && TryRecentSubmit(key, out existing))
            {
                createdCallback?.Invoke(false);
                return existing;
            }

            var (id, created) = insert();
            if (key != null)
                RememberSubmit(key, id);
            createdCallback?.Invoke(created);
            return id;
        }
    }

    public int CreateTransaction(
        string type,
        string amountInput,
        int? categoryId,
        ulong spentByUserId,
        string transactionDate,
        string? note,
        string? receiptUrl,
        string? merchant,
        int? accountId,
        bool isPending,
        string currency,
        double exchangeRateToHome,
        List<BudgetTransactionSplitModel>? splits,
        List<string>? tags,
        ulong actor,
        List<BudgetShareChargeInput>? shareCharges = null,
        List<BudgetSharePaymentInput>? sharePayments = null,
        string? submitKey = null,
        bool collapseAccidentalDuplicate = false,
        Action<bool>? createdCallback = null)
    {
        if (!IsSubmitKey(submitKey) && !collapseAccidentalDuplicate)
        {
            var id = InsertTransaction(
                type, amountInput, categoryId, spentByUserId, transactionDate, note, receiptUrl, merchant,
                accountId, isPending, currency, exchangeRateToHome, splits, tags, actor, shareCharges, sharePayments,
                collapseRecent: false, out var created);
            createdCallback?.Invoke(created);
            return id;
        }

        return WithDuplicateGuard(submitKey, createdCallback, () =>
        {
            var id = InsertTransaction(
                type, amountInput, categoryId, spentByUserId, transactionDate, note, receiptUrl, merchant,
                accountId, isPending, currency, exchangeRateToHome, splits, tags, actor, shareCharges, sharePayments,
                collapseRecent: collapseAccidentalDuplicate, out var created);
            return (id, created);
        });
    }

    private int InsertTransaction(
        string type,
        string amountInput,
        int? categoryId,
        ulong spentByUserId,
        string transactionDate,
        string? note,
        string? receiptUrl,
        string? merchant,
        int? accountId,
        bool isPending,
        string currency,
        double exchangeRateToHome,
        List<BudgetTransactionSplitModel>? splits,
        List<string>? tags,
        ulong actor,
        List<BudgetShareChargeInput>? shareCharges,
        List<BudgetSharePaymentInput>? sharePayments,
        bool collapseRecent,
        out bool created)
    {
        created = false;
        type = NormalizeTransactionType(type);
        var amount = EvaluateAmount(amountInput);
        if (amount <= 0)
            throw new ArgumentException("Amount must be positive.");

        if (sharePayments is { Count: > 0 } && type.Equals("income", StringComparison.OrdinalIgnoreCase))
            type = "reimbursement";
        var isExpense = type.Equals("expense", StringComparison.OrdinalIgnoreCase);
        var isIncomeLike = IsIncomeLikeType(type);
        if (!isExpense && shareCharges is { Count: > 0 })
            throw new ArgumentException("Charges to others can only be added on an expense.");
        if (!isIncomeLike && sharePayments is { Count: > 0 })
            throw new ArgumentException("Reimbursements can only be applied to money received.");
        if (type.Equals("reimbursement", StringComparison.OrdinalIgnoreCase) &&
            (sharePayments == null || !sharePayments.Any(p => p.Amount > ShareMoneyEpsilon)))
            throw new ArgumentException("Pick at least one charge this reimbursement covers.");

        using var conn = _db.GetConnection();
        conn.Open();
        using var tx = conn.BeginTransaction();

        int accId;
        if (isIncomeLike)
        {
            // Income/reimbursement may land in any account; prefer checking/savings when unspecified.
            accId = accountId ?? FindDefaultDepositAccountId(conn) ?? GetDefaultAccountId(conn);
        }
        else
        {
            accId = accountId ?? GetDefaultAccountId(conn);
        }
        if (!categoryId.HasValue)
            categoryId = ResolveCategoryFromRules(merchant, note);

        var storedCurrency = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
        var storedRate = exchangeRateToHome <= 0 ? 1 : exchangeRateToHome;
        string? fingerprint = null;
        if (collapseRecent)
        {
            fingerprint = TransactionFingerprint(
                type, amount, amountInput, categoryId, spentByUserId, accId, note, receiptUrl, merchant,
                transactionDate, isPending, storedCurrency, storedRate, splits, tags, shareCharges, sharePayments);
            if (MatchRecent(fingerprint) is int recentId)
                return recentId;
        }

        var id = InsertTransactionRows(
            conn, tx, type, amount, amountInput, categoryId, spentByUserId, accId, note, receiptUrl, merchant,
            transactionDate, isPending, storedCurrency, storedRate, splits, tags, shareCharges, sharePayments);
        tx.Commit();
        if (fingerprint != null)
            RememberRecent(fingerprint, id);

        _undo.LogAction(actor, "create", "budget", id, "");
        Audit(actor, "transaction", id, "create");
        created = true;
        return id;
    }

    /// <summary>
    /// Inserts the transaction row, its splits/tags/share rows and applies the account balance
    /// effect, all on the caller's transaction. Does not commit and writes no undo/audit entry,
    /// so callers decide what history (if any) the insert produces.
    /// </summary>
    private int InsertTransactionRows(
        SqliteConnection conn,
        SqliteTransaction tx,
        string type,
        double amount,
        string amountInput,
        int? categoryId,
        ulong spentByUserId,
        int accId,
        string? note,
        string? receiptUrl,
        string? merchant,
        string transactionDate,
        bool isPending,
        string storedCurrency,
        double storedRate,
        List<BudgetTransactionSplitModel>? splits,
        List<string>? tags,
        List<BudgetShareChargeInput>? shareCharges,
        List<BudgetSharePaymentInput>? sharePayments)
    {
        // Stored type and balance sign must agree for every caller (API, bot, recurring, CSV).
        type = NormalizeTransactionType(type);
        amount = BudgetMoney.Round(amount);
        var isExpense = type.Equals("expense", StringComparison.OrdinalIgnoreCase);
        var isIncomeLike = IsIncomeLikeType(type);
        // Every insert path (API, bot, CSV, recurring) ends here, so this is the one guard.
        EnsureNotInvestmentTarget(conn, tx, accId, type);

        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO BudgetTransactions
            (Type, Amount, AmountInput, CategoryId, SpentByUserId, AccountId, Note, ReceiptUrl, Merchant,
             TransactionDate, IsPending, Currency, ExchangeRateToHome)
            VALUES ($type, $amt, $input, $cat, $user, $acc, $note, $receipt, $merchant, $date, $pend, $cur, $rate)";
        cmd.Parameters.AddWithValue("$type", type);
        cmd.Parameters.AddWithValue("$amt", amount);
        cmd.Parameters.AddWithValue("$input", amountInput);
        cmd.Parameters.AddWithValue("$cat", (object?)categoryId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$user", (long)spentByUserId);
        cmd.Parameters.AddWithValue("$acc", accId);
        cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$receipt", (object?)receiptUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$merchant", (object?)merchant ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$date", transactionDate);
        cmd.Parameters.AddWithValue("$pend", isPending ? 1 : 0);
        cmd.Parameters.AddWithValue("$cur", storedCurrency);
        cmd.Parameters.AddWithValue("$rate", storedRate);
        cmd.ExecuteNonQuery();

        var id = ReadLastId(conn);
        if (splits is { Count: > 0 })
            SaveSplits(conn, tx, id, splits);
        if (tags is { Count: > 0 })
            SaveTags(conn, tx, id, tags);
        if (isExpense && shareCharges is { Count: > 0 })
            SaveShareCharges(conn, tx, id, amount, shareCharges);
        if (isIncomeLike && sharePayments is { Count: > 0 })
            SaveSharePayments(conn, tx, id, amount, sharePayments);

        ApplyAccountDelta(conn, tx, accId, type, amount, null);
        return id;
    }

    public int CreateTransfer(
        string amountInput,
        int fromAccountId,
        int toAccountId,
        string transactionDate,
        string? note,
        ulong actor,
        string? toAmountInput = null,
        string? merchant = null,
        string? submitKey = null,
        bool collapseAccidentalDuplicate = false,
        Action<bool>? createdCallback = null)
    {
        var amount = EvaluateAmount(amountInput);
        if (amount <= 0)
            throw new ArgumentException("Amount paid must be positive.");
        var toAmount = ResolveTransferReceivedAmount(amount, toAmountInput);
        if (fromAccountId == toAccountId)
            throw new ArgumentException("Transfer requires two different accounts.");

        int Insert()
        {
            using var conn = _db.GetConnection();
            conn.Open();
            using var tx = conn.BeginTransaction();
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO BudgetTransactions
                (Type, Amount, AmountInput, SpentByUserId, AccountId, TransferToAccountId, TransferToAmount, Note, Merchant, TransactionDate)
                VALUES ('transfer', $amt, $input, $user, $from, $to, $toAmt, $note, $merchant, $date)";
            cmd.Parameters.AddWithValue("$amt", amount);
            cmd.Parameters.AddWithValue("$input", amountInput);
            cmd.Parameters.AddWithValue("$user", (long)actor);
            cmd.Parameters.AddWithValue("$from", fromAccountId);
            cmd.Parameters.AddWithValue("$to", toAccountId);
            cmd.Parameters.AddWithValue("$toAmt", toAmount);
            cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$merchant", string.IsNullOrWhiteSpace(merchant) ? DBNull.Value : merchant.Trim());
            cmd.Parameters.AddWithValue("$date", transactionDate);
            cmd.ExecuteNonQuery();
            var id = ReadLastId(conn);
            ApplyAccountDelta(conn, tx, fromAccountId, "transfer_out", amount, toAccountId);
            ApplyAccountDelta(conn, tx, toAccountId, "transfer_in", toAmount, fromAccountId);
            tx.Commit();
            Audit(actor, "transaction", id, "transfer");
            return id;
        }

        if (!IsSubmitKey(submitKey) && !collapseAccidentalDuplicate)
        {
            var id = Insert();
            createdCallback?.Invoke(true);
            return id;
        }

        var fingerprint = TransferFingerprint(
            amount, amountInput, toAmount, fromAccountId, toAccountId, transactionDate, note, merchant, actor);
        return WithDuplicateGuard(submitKey, createdCallback, () =>
        {
            if (collapseAccidentalDuplicate && MatchRecent(fingerprint) is int recentId)
                return (recentId, false);
            var id = Insert();
            if (collapseAccidentalDuplicate)
                RememberRecent(fingerprint, id);
            return (id, true);
        });
    }

    private int? MatchRecent(string fingerprint)
    {
        if (_recentCreates.TryGetValue(fingerprint, out var hit) &&
            DateTime.UtcNow.Ticks - hit.Ticks <= TimeSpan.FromSeconds(AccidentalDuplicateSeconds).Ticks)
            return hit.Id;
        return null;
    }

    private void RememberRecent(string fingerprint, int id)
    {
        var now = DateTime.UtcNow.Ticks;
        _recentCreates[fingerprint] = (id, now);
        if (_recentCreates.Count <= 64) return;
        var window = TimeSpan.FromSeconds(AccidentalDuplicateSeconds).Ticks;
        foreach (var entry in _recentCreates)
        {
            if (now - entry.Value.Ticks > window)
                _recentCreates.TryRemove(entry.Key, out _);
        }
    }

    private static string TransactionFingerprint(
        string type,
        double amount,
        string amountInput,
        int? categoryId,
        ulong spentByUserId,
        int accountId,
        string? note,
        string? receiptUrl,
        string? merchant,
        string transactionDate,
        bool isPending,
        string currency,
        double exchangeRate,
        List<BudgetTransactionSplitModel>? splits,
        List<string>? tags,
        List<BudgetShareChargeInput>? shareCharges,
        List<BudgetSharePaymentInput>? sharePayments)
    {
        var culture = CultureInfo.InvariantCulture;
        var splitText = splits == null
            ? ""
            : string.Join(";", splits.Select(s =>
                $"{s.CategoryId}:{s.SpentByUserId}:{s.Amount.ToString("0.00", culture)}"));
        var tagText = tags == null
            ? ""
            : string.Join(";", tags.Select(t => t.Trim()).Where(t => t.Length > 0).OrderBy(t => t, StringComparer.OrdinalIgnoreCase));
        var chargeText = shareCharges == null
            ? ""
            : string.Join(";", shareCharges.Select(c =>
                $"{c.OwedByUserId}:{c.OwedByLabel}:{c.Amount.ToString("0.00", culture)}"));
        var payText = sharePayments == null
            ? ""
            : string.Join(";", sharePayments.Select(p =>
                $"{p.ChargeId}:{p.Amount.ToString("0.00", culture)}"));
        return string.Join("|",
            type.Trim().ToLowerInvariant(),
            amount.ToString("0.00", culture),
            amountInput.Trim(),
            categoryId?.ToString(culture) ?? "",
            spentByUserId.ToString(culture),
            accountId.ToString(culture),
            (note ?? "").Trim(),
            (receiptUrl ?? "").Trim(),
            (merchant ?? "").Trim(),
            transactionDate.Trim(),
            isPending ? "1" : "0",
            currency,
            exchangeRate.ToString("0.####", culture),
            splitText,
            tagText,
            chargeText,
            payText);
    }

    private static string TransferFingerprint(
        double amount,
        string amountInput,
        double toAmount,
        int fromAccountId,
        int toAccountId,
        string transactionDate,
        string? note,
        string? merchant,
        ulong actor)
    {
        var culture = CultureInfo.InvariantCulture;
        return string.Join("|",
            "transfer",
            amount.ToString("0.00", culture),
            amountInput.Trim(),
            toAmount.ToString("0.00", culture),
            fromAccountId.ToString(culture),
            toAccountId.ToString(culture),
            transactionDate.Trim(),
            (note ?? "").Trim(),
            (merchant ?? "").Trim(),
            actor.ToString(culture));
    }

    public bool UpdateTransaction(
        int id,
        string? amountInput,
        int? categoryId,
        ulong? spentByUserId,
        string? transactionDate,
        string? note,
        string? receiptUrl,
        string? merchant,
        bool? isPending,
        string? clearedAt,
        List<BudgetTransactionSplitModel>? splits,
        List<string>? tags,
        int? accountId,
        bool applyAccountId,
        bool applyReceiptUrl,
        ulong actor,
        int? transferToAccountId = null,
        bool applyTransferToAccountId = false,
        List<BudgetShareChargeInput>? shareCharges = null,
        bool applyShareCharges = false,
        List<BudgetSharePaymentInput>? sharePayments = null,
        bool applySharePayments = false,
        string? transferToAmountInput = null,
        bool applyTransferToAmount = false)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        // BEGIN IMMEDIATE: take the write lock before reading the row, so the balance revert
        // below is computed from the row exactly as it is when the change is applied.
        using var tx = conn.BeginTransaction(deferred: false);

        var existing = LoadTransactionForWrite(conn, tx, id);
        if (existing == null)
            return false;

        // A value update stores a signed change in value, which the positive-amount edit rules cannot
        // express. Re-enter the total instead (and delete this row if it was a mistake).
        if (existing.Type.Trim().Equals(BudgetAccountBalance.ValuationType, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Value updates can't be edited. Delete it or enter a new total.");

        double? amount = null;
        if (!string.IsNullOrWhiteSpace(amountInput))
        {
            // A typo must not silently turn into a $0.00 row (and a zeroed balance effect).
            if (!TryEvaluateAmount(amountInput, out var parsed))
                throw new ArgumentException("Amount is not a valid number.");
            if (parsed <= 0 && !existing.Type.Equals("opening_balance", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Amount must be positive.");
            amount = parsed;
        }

        var newAmount = amount ?? existing.Amount;
        var isTransfer = string.Equals(existing.Type, "transfer", StringComparison.OrdinalIgnoreCase);
        var defaultAccountId = BudgetAccountBalance.ResolveDefaultAccountId(conn, tx);
        var existingReceived = BudgetAccountBalance.TransferReceivedAmount(existing);
        var newReceived = existingReceived;
        if (isTransfer)
        {
            if (applyTransferToAmount)
                newReceived = ResolveTransferReceivedAmount(newAmount, transferToAmountInput);
            else if (amount.HasValue && Math.Abs(existingReceived - existing.Amount) < 0.0001)
                newReceived = newAmount;
        }

        int? newFrom = existing.AccountId;
        int? newTo = existing.TransferToAccountId;
        if (applyAccountId)
            newFrom = isTransfer ? accountId : (accountId ?? defaultAccountId);
        if (applyTransferToAccountId)
            newTo = transferToAccountId;

        if (isTransfer && (applyAccountId || applyTransferToAccountId))
        {
            if (newFrom is null || newTo is null || newFrom == newTo)
                throw new ArgumentException("Transfer requires two different accounts.");
        }

        // Moving spend/income onto an investment account is rejected (rows already there stay editable).
        if (applyAccountId && !isTransfer && newFrom is int targetAccountId)
            EnsureNotInvestmentTarget(conn, tx, targetAccountId, existing.Type);

        var nextType = existing.Type;
        if (applySharePayments && IsIncomeLikeType(existing.Type))
            nextType = sharePayments is { Count: > 0 } ? "reimbursement" : "income";
        if (applyShareCharges && !string.Equals(existing.Type, "expense", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Charges to others can only be added on an expense.");
        if (applySharePayments && !IsIncomeLikeType(existing.Type))
            throw new ArgumentException("Reimbursements can only be applied to money received.");

        var shareOwed = applyShareCharges
            ? (shareCharges ?? new List<BudgetShareChargeInput>()).Where(c => c.Amount > ShareMoneyEpsilon).Sum(c => c.Amount)
            : ExistingShareChargeTotal(existing);
        if (string.Equals(existing.Type, "expense", StringComparison.OrdinalIgnoreCase) &&
            shareOwed > newAmount + ShareMoneyEpsilon)
            throw new ArgumentException("Charges to others cannot exceed the expense.");

        var balancesChanged = Math.Abs(newAmount - existing.Amount) > 0.0001
            || Math.Abs(newReceived - existingReceived) > 0.0001
            || !Nullable.Equals(newFrom, existing.AccountId)
            || !Nullable.Equals(newTo, existing.TransferToAccountId);

        if (balancesChanged)
            BudgetAccountBalance.RevertTransaction(conn, tx, existing, defaultAccountId);

        var sets = new List<string>();
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (amount.HasValue)
        {
            sets.Add("Amount=$amt");
            cmd.Parameters.AddWithValue("$amt", amount.Value);
            sets.Add("AmountInput=$input");
            cmd.Parameters.AddWithValue("$input", amountInput!);
        }
        if (categoryId.HasValue)
        {
            sets.Add("CategoryId=$cat");
            cmd.Parameters.AddWithValue("$cat", categoryId.Value);
        }
        if (spentByUserId.HasValue)
        {
            sets.Add("SpentByUserId=$user");
            cmd.Parameters.AddWithValue("$user", (long)spentByUserId.Value);
        }
        if (!string.IsNullOrWhiteSpace(transactionDate))
        {
            sets.Add("TransactionDate=$date");
            cmd.Parameters.AddWithValue("$date", transactionDate);
        }
        if (note != null)
        {
            sets.Add("Note=$note");
            cmd.Parameters.AddWithValue("$note", note);
        }
        if (applyReceiptUrl)
        {
            sets.Add("ReceiptUrl=$receipt");
            cmd.Parameters.AddWithValue("$receipt", string.IsNullOrWhiteSpace(receiptUrl) ? DBNull.Value : receiptUrl);
        }
        if (merchant != null)
        {
            sets.Add("Merchant=$merchant");
            cmd.Parameters.AddWithValue("$merchant", merchant);
        }
        if (isPending.HasValue)
        {
            sets.Add("IsPending=$pend");
            cmd.Parameters.AddWithValue("$pend", isPending.Value ? 1 : 0);
        }
        if (clearedAt != null)
        {
            sets.Add("ClearedAt=$cleared");
            cmd.Parameters.AddWithValue("$cleared", string.IsNullOrWhiteSpace(clearedAt) ? DBNull.Value : clearedAt);
        }

        if (applyAccountId)
        {
            sets.Add("AccountId=$acc");
            cmd.Parameters.AddWithValue("$acc", (object?)newFrom ?? DBNull.Value);
        }
        if (applyTransferToAccountId && isTransfer)
        {
            sets.Add("TransferToAccountId=$to");
            cmd.Parameters.AddWithValue("$to", (object?)newTo ?? DBNull.Value);
        }
        if (isTransfer && (applyTransferToAmount || Math.Abs(newReceived - existingReceived) > 0.0001))
        {
            sets.Add("TransferToAmount=$toAmt");
            cmd.Parameters.AddWithValue("$toAmt", newReceived);
        }
        if (!string.Equals(nextType, existing.Type, StringComparison.OrdinalIgnoreCase))
        {
            sets.Add("Type=$shareType");
            cmd.Parameters.AddWithValue("$shareType", nextType);
        }

        if (sets.Count == 0 && splits == null && tags == null && !applyAccountId && !applyReceiptUrl &&
            !applyTransferToAccountId && !applyShareCharges && !applySharePayments && !applyTransferToAmount)
            return false;

        if (sets.Count > 0)
        {
            cmd.CommandText = $"UPDATE BudgetTransactions SET {string.Join(", ", sets)} WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            // The row was read under this same write lock, so anything but exactly one row means
            // state changed underneath us. Throwing rolls back the balance revert above.
            var updatedRows = cmd.ExecuteNonQuery();
            if (updatedRows != 1)
                throw new BudgetConflictException(
                    $"Transaction {id} changed while it was being updated; nothing was saved. Reload and try again.");
        }

        if (splits != null)
        {
            DeleteSplits(conn, tx, id);
            if (splits.Count > 0)
                SaveSplits(conn, tx, id, splits);
        }

        if (tags != null)
        {
            DeleteTags(conn, tx, id);
            if (tags.Count > 0)
                SaveTags(conn, tx, id, tags);
        }

        if (applyShareCharges)
            SaveShareCharges(conn, tx, id, newAmount, shareCharges);
        if (applySharePayments)
            SaveSharePayments(conn, tx, id, newAmount, sharePayments);

        if (balancesChanged)
        {
            var updated = new BudgetTransactionListItemModel
            {
                Id = existing.Id,
                Type = nextType,
                Amount = newAmount,
                AccountId = newFrom,
                TransferToAccountId = newTo,
                TransferToAmount = isTransfer ? newReceived : null
            };
            BudgetAccountBalance.ApplyTransaction(conn, tx, updated, defaultAccountId);
        }

        tx.Commit();
        Audit(actor, "transaction", id, "update");
        return true;
    }

    /// <summary>
    /// Deletes the transaction and reverts its balance effect in one write transaction.
    /// Returns false when the row does not exist (never existed, or a concurrent delete won):
    /// no balance is touched in that case, so two overlapping deletes revert exactly once.
    /// </summary>
    public bool DeleteTransaction(int id, ulong actor)
    {
        string json;
        using (var conn = _db.GetConnection())
        {
            conn.Open();
            // BEGIN IMMEDIATE before the read: the row we revert is the row we delete.
            using var tx = conn.BeginTransaction(deferred: false);

            var row = LoadTransactionForWrite(conn, tx, id);
            if (row == null)
                return false;

            json = JsonSerializer.Serialize(row);
            var defaultAccountId = BudgetAccountBalance.ResolveDefaultAccountId(conn, tx);
            BudgetAccountBalance.RevertTransaction(conn, tx, row, defaultAccountId);
            DeleteShareRowsForTransaction(conn, tx, id);

            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM BudgetTransactions WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            var deletedRows = cmd.ExecuteNonQuery();
            if (deletedRows != 1)
                throw new BudgetConflictException(
                    $"Transaction {id} changed while it was being deleted; nothing was removed. Reload and try again.");

            tx.Commit();
        }

        _undo.LogAction(actor, "delete", "budget", id, json);
        Audit(actor, "transaction", id, "delete");
        return true;
    }

    public BudgetTransactionListItemModel? GetTransactionById(int id)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var tx = conn.BeginTransaction(deferred: true);
        return LoadTransactionHydrated(conn, tx, id);
    }

    /// <summary>Full row (splits, tags, share summary) read on the caller's transaction.</summary>
    private BudgetTransactionListItemModel? LoadTransactionHydrated(
        SqliteConnection conn, SqliteTransaction tx, int id)
    {
        var row = LoadTransactionRow(conn, tx, id);
        if (row == null) return null;

        var list = new List<BudgetTransactionListItemModel> { row };
        HydrateTransactionChildren(conn, tx, list);
        AttachShareSummariesScoped(conn, tx, list);
        return row;
    }

    /// <summary>
    /// Reads the row for update/delete. Callers must already hold a write transaction
    /// (<c>BEGIN IMMEDIATE</c>) so the row cannot change between this read and the write.
    /// </summary>
    private BudgetTransactionListItemModel? LoadTransactionForWrite(
        SqliteConnection conn, SqliteTransaction tx, int id) =>
        LoadTransactionHydrated(conn, tx, id);

    /// <summary>Full history for reporting/export; ledger pages use the paged query above.</summary>
    private List<BudgetTransactionListItemModel> LoadAllTransactions()
    {
        using var conn = _db.GetConnection();
        conn.Open();

        var cmd = conn.CreateCommand();
        cmd.CommandText = TransactionSelectSql + " ORDER BY t.Id DESC";

        var list = new List<BudgetTransactionListItemModel>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                list.Add(ReadTransaction(reader));
        }

        foreach (var t in list)
        {
            t.Splits = LoadSplits(conn, t.Id);
            t.Tags = LoadTagNames(conn, t.Id);
        }

        AttachShareSummaries(conn, list);
        return list;
    }

    private static List<BudgetTransactionSplitModel> LoadSplits(SqliteConnection conn, int transactionId)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT Id, CategoryId, SpentByUserId, Amount FROM BudgetTransactionSplits
            WHERE TransactionId=$id";
        cmd.Parameters.AddWithValue("$id", transactionId);
        var list = new List<BudgetTransactionSplitModel>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new BudgetTransactionSplitModel
            {
                Id = reader.GetInt32(0),
                CategoryId = reader.IsDBNull(1) ? null : reader.GetInt32(1),
                SpentByUserId = reader.IsDBNull(2) ? null : (ulong)reader.GetInt64(2),
                Amount = reader.GetDouble(3)
            });
        }
        return list;
    }

    private static List<string> LoadTagNames(SqliteConnection conn, int transactionId)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT tg.Name FROM BudgetTransactionTags tt
            JOIN BudgetTags tg ON tg.Id = tt.TagId
            WHERE tt.TransactionId=$id";
        cmd.Parameters.AddWithValue("$id", transactionId);
        var list = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    }

    private static void SaveSplits(SqliteConnection conn, SqliteTransaction tx, int transactionId,
        List<BudgetTransactionSplitModel> splits)
    {
        foreach (var s in splits)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO BudgetTransactionSplits (TransactionId, CategoryId, SpentByUserId, Amount)
                VALUES ($tid, $cat, $user, $amt)";
            cmd.Parameters.AddWithValue("$tid", transactionId);
            cmd.Parameters.AddWithValue("$cat", (object?)s.CategoryId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$user", s.SpentByUserId.HasValue ? (long)s.SpentByUserId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$amt", s.Amount);
            cmd.ExecuteNonQuery();
        }
    }

    private static void DeleteSplits(SqliteConnection conn, SqliteTransaction tx, int transactionId)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM BudgetTransactionSplits WHERE TransactionId=$id";
        cmd.Parameters.AddWithValue("$id", transactionId);
        cmd.ExecuteNonQuery();
    }

    private static void SaveTags(SqliteConnection conn, SqliteTransaction tx, int transactionId, List<string> tags)
    {
        foreach (var name in tags.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var tagId = EnsureTag(conn, tx, name.Trim());
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR IGNORE INTO BudgetTransactionTags (TransactionId, TagId) VALUES ($tid, $tag)";
            cmd.Parameters.AddWithValue("$tid", transactionId);
            cmd.Parameters.AddWithValue("$tag", tagId);
            cmd.ExecuteNonQuery();
        }
    }

    private static void DeleteTags(SqliteConnection conn, SqliteTransaction tx, int transactionId)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM BudgetTransactionTags WHERE TransactionId=$id";
        cmd.Parameters.AddWithValue("$id", transactionId);
        cmd.ExecuteNonQuery();
    }

    private static int EnsureTag(SqliteConnection conn, SqliteTransaction tx, string name)
    {
        var find = conn.CreateCommand();
        find.Transaction = tx;
        find.CommandText = "SELECT Id FROM BudgetTags WHERE Name=$n COLLATE NOCASE";
        find.Parameters.AddWithValue("$n", name);
        var existing = find.ExecuteScalar();
        if (existing != null)
            return Convert.ToInt32(existing);

        var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO BudgetTags (Name) VALUES ($n)";
        ins.Parameters.AddWithValue("$n", name);
        ins.ExecuteNonQuery();
        return ReadLastId(conn);
    }

    private static int GetDefaultAccountId(SqliteConnection conn)
    {
        var cmd = conn.CreateCommand();
        // Never an investment account: spend/income without an account must not land on one.
        cmd.CommandText =
            $"SELECT Id FROM BudgetAccounts WHERE IsActive=1 AND {BudgetAccountBalance.NotInvestmentAccountSql} ORDER BY Id LIMIT 1";
        var v = cmd.ExecuteScalar();
        if (v == null)
        {
            cmd.CommandText =
                $"SELECT Id FROM BudgetAccounts WHERE {BudgetAccountBalance.NotInvestmentAccountSql} ORDER BY Id LIMIT 1";
            v = cmd.ExecuteScalar();
        }

        return v == null ? 1 : Convert.ToInt32(v);
    }

    private static void ReverseAccountDelta(SqliteConnection conn, SqliteTransaction tx, int accountId, string type,
        double amount)
    {
        if (type.Equals("opening_balance", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("income", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("reimbursement", StringComparison.OrdinalIgnoreCase))
        {
            ApplyAccountDelta(conn, tx, accountId, "expense", amount, null);
            return;
        }

        if (type.Equals("expense", StringComparison.OrdinalIgnoreCase))
            ApplyAccountDelta(conn, tx, accountId, "income", amount, null);
    }

    private static double ResolveTransferReceivedAmount(double fromAmount, string? toAmountInput)
    {
        if (string.IsNullOrWhiteSpace(toAmountInput))
            return fromAmount;
        var toAmount = EvaluateAmount(toAmountInput);
        if (toAmount <= 0)
            throw new ArgumentException("Amount received must be positive.");
        return toAmount;
    }

    private static void ApplyAccountDelta(SqliteConnection conn, SqliteTransaction tx, int accountId, string type,
        double amount, int? transferOther)
    {
        // One implementation for every balance write (see BudgetAccountBalance): case-insensitive
        // type match, cent-rounded delta, and a hard failure when the account does not exist.
        _ = transferOther;
        BudgetAccountBalance.ApplyTyped(conn, tx, accountId, type, amount);
    }
}

/// <summary>
/// A budget write found the stored state different from what it just read under the write lock.
/// The write is rolled back; callers should surface this as a conflict (HTTP 409), not a server error.
/// </summary>
public sealed class BudgetConflictException : InvalidOperationException
{
    public BudgetConflictException(string message) : base(message) { }
}
