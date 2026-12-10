using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

public partial class BudgetService
{
    // ——— Accounts ———

    public List<BudgetAccountModel> GetAccounts(bool activeOnly = true)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT a.Id, a.Name, a.AccountType, a.Currency, a.CreditLimit, a.CurrentBalance, a.IsActive, a.Color,
                   t.Id, t.Amount, t.TransactionDate, a.SortOrder
            FROM BudgetAccounts a
            LEFT JOIN (
                SELECT AccountId, MIN(Id) AS OpeningId
                FROM BudgetTransactions
                WHERE Type = 'opening_balance'
                GROUP BY AccountId
            ) o ON o.AccountId = a.Id
            LEFT JOIN BudgetTransactions t ON t.Id = o.OpeningId" +
            (activeOnly ? " WHERE a.IsActive=1" : "") + " ORDER BY a.SortOrder, a.Id";
        var list = new List<BudgetAccountModel>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new BudgetAccountModel
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                AccountType = reader.GetString(2),
                Currency = reader.GetString(3),
                CreditLimit = reader.IsDBNull(4) ? null : reader.GetDouble(4),
                // Display value is whole cents even if an older row carries float noise.
                CurrentBalance = BudgetMoney.Round(reader.GetDouble(5)),
                IsActive = reader.GetInt64(6) != 0,
                Color = reader.IsDBNull(7) ? null : reader.GetString(7),
                OpeningBalanceTransactionId = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                OpeningBalanceAmount = reader.IsDBNull(9) ? null : BudgetMoney.Round(reader.GetDouble(9)),
                OpeningBalanceDate = reader.IsDBNull(10) ? null : reader.GetString(10),
                SortOrder = reader.IsDBNull(11) ? 0 : reader.GetInt32(11)
            });
        }

        return list;
    }

    public bool SetAccountActive(int id, bool isActive, ulong actor)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var tx = conn.BeginTransaction(deferred: false);

        var preDefault = BudgetAccountBalance.ResolveDefaultAccountId(conn, tx);
        var postDefault = BudgetAccountBalance.ResolveDefaultAccountId(
            conn, tx, overrideAccountId: id, overrideIsNonInvestment: null, overrideIsActive: isActive);
        if (postDefault != preDefault)
            PinNullTransactionsToAccount(conn, tx, preDefault, actor);

        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE BudgetAccounts SET IsActive=$a WHERE Id=$id";
        cmd.Parameters.AddWithValue("$a", isActive ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", id);
        var ok = cmd.ExecuteNonQuery() > 0;
        tx.Commit();
        if (ok) Audit(actor, "account", id, isActive ? "activate" : "archive");
        return ok;
    }

    public void ReorderAccounts(IReadOnlyList<int> orderedIds, ulong actor)
    {
        if (orderedIds.Count == 0)
            throw new ArgumentException("accountIds required.");

        using var conn = _db.GetConnection();
        conn.Open();
        using var tx = conn.BeginTransaction();

        var all = new List<int>();
        var read = conn.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT Id FROM BudgetAccounts ORDER BY SortOrder, Id";
        using (var reader = read.ExecuteReader())
        {
            while (reader.Read())
                all.Add(reader.GetInt32(0));
        }

        var known = all.ToHashSet();
        var incoming = new List<int>();
        var seen = new HashSet<int>();
        foreach (var id in orderedIds)
        {
            if (!known.Contains(id) || !seen.Add(id))
                continue;
            incoming.Add(id);
        }

        if (incoming.Count == 0)
            throw new ArgumentException("No matching accounts.");

        var incomingSet = incoming.ToHashSet();
        var slots = new List<int>();
        for (var i = 0; i < all.Count; i++)
        {
            if (incomingSet.Contains(all[i]))
                slots.Add(i);
        }

        var merged = all.ToArray();
        for (var i = 0; i < slots.Count && i < incoming.Count; i++)
            merged[slots[i]] = incoming[i];

        for (var i = 0; i < merged.Length; i++)
        {
            var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE BudgetAccounts SET SortOrder=$s WHERE Id=$id";
            upd.Parameters.AddWithValue("$s", i);
            upd.Parameters.AddWithValue("$id", merged[i]);
            upd.ExecuteNonQuery();
        }

        tx.Commit();
        Audit(actor, "account", 0, "reorder");
    }

    public int CreateAccount(string name, string accountType, string currency, double? creditLimit, ulong actor,
        string? color = null)
    {
        var normalizedType = string.IsNullOrWhiteSpace(accountType) ? "checking" : accountType.Trim();
        using var conn = _db.GetConnection();
        conn.Open();
        using var tx = conn.BeginTransaction(deferred: false);

        if (!BudgetAccountBalance.IsInvestmentTypeSql(normalizedType))
        {
            var preDefault = BudgetAccountBalance.ResolveDefaultAccountId(conn, tx);
            var postDefault = BudgetAccountBalance.ResolveDefaultAccountId(
                conn, tx, overrideAccountId: null, overrideIsNonInvestment: null, overrideIsActive: null,
                includeNewActiveNonInvestment: true);
            if (postDefault != preDefault)
                PinNullTransactionsToAccount(conn, tx, preDefault, actor);
        }

        var nextOrder = conn.CreateCommand();
        nextOrder.Transaction = tx;
        nextOrder.CommandText = "SELECT COALESCE(MAX(SortOrder), 0) + 1 FROM BudgetAccounts";
        var sortOrder = Convert.ToInt32(nextOrder.ExecuteScalar());
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO BudgetAccounts (Name, AccountType, Currency, CreditLimit, Color, SortOrder)
            VALUES ($n, $t, $c, $lim, $color, $ord)";
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$t", normalizedType);
        cmd.Parameters.AddWithValue("$c", string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant());
        cmd.Parameters.AddWithValue("$lim", (object?)creditLimit ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$color", DbColor(color));
        cmd.Parameters.AddWithValue("$ord", sortOrder);
        cmd.ExecuteNonQuery();

        using var idCmd = conn.CreateCommand();
        idCmd.Transaction = tx;
        idCmd.CommandText = "SELECT last_insert_rowid()";
        var id = Convert.ToInt32(idCmd.ExecuteScalar());
        tx.Commit();
        Audit(actor, "account", id, "create");
        return id;
    }

    public bool UpdateAccount(
        int id,
        string? name,
        string? accountType,
        string? currency,
        double? creditLimit,
        string? color,
        bool applyColor,
        ulong actor)
    {
        var sets = new List<string>();
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        if (!string.IsNullOrWhiteSpace(name))
        {
            sets.Add("Name=$n");
            cmd.Parameters.AddWithValue("$n", name.Trim());
        }
        var nextType = string.IsNullOrWhiteSpace(accountType) ? null : accountType.Trim();
        if (nextType != null)
        {
            sets.Add("AccountType=$t");
            cmd.Parameters.AddWithValue("$t", nextType);
        }
        var nextCurrency = string.IsNullOrWhiteSpace(currency) ? null : currency.Trim().ToUpperInvariant();
        if (nextCurrency != null)
        {
            sets.Add("Currency=$c");
            cmd.Parameters.AddWithValue("$c", nextCurrency);
        }
        if (creditLimit.HasValue)
        {
            sets.Add("CreditLimit=$lim");
            cmd.Parameters.AddWithValue("$lim", creditLimit.Value);
        }
        if (applyColor)
        {
            sets.Add("Color=$color");
            cmd.Parameters.AddWithValue("$color", DbColor(color));
        }
        if (sets.Count == 0)
            return false;

        using var tx = conn.BeginTransaction(deferred: false);
        cmd.Transaction = tx;

        if (nextType != null || nextCurrency != null)
        {
            using var read = conn.CreateCommand();
            read.Transaction = tx;
            read.CommandText = "SELECT AccountType, Currency FROM BudgetAccounts WHERE Id=$id";
            read.Parameters.AddWithValue("$id", id);
            using var reader = read.ExecuteReader();
            if (!reader.Read())
                return false;
            var existingType = reader.GetString(0);
            var existingCurrency = reader.GetString(1);
            reader.Close();

            var existingIsInvestmentSql = BudgetAccountBalance.IsInvestmentTypeSql(existingType);
            var nextIsInvestmentSql = nextType != null ? BudgetAccountBalance.IsInvestmentTypeSql(nextType) : existingIsInvestmentSql;
            var convertingInvestment = nextType != null && existingIsInvestmentSql != nextIsInvestmentSql;
            // Whitespace-only currency differences are not a currency change; the stored value is
            // normalized on write, so this only affects legacy padded rows.
            var changingCurrency = nextCurrency != null && !string.Equals(existingCurrency.Trim(), nextCurrency.Trim(), StringComparison.OrdinalIgnoreCase);

            var defaultAccountId = BudgetAccountBalance.ResolveDefaultAccountId(conn, tx);
            var prospectiveDefaultAccountId = nextType != null
                ? BudgetAccountBalance.ResolveDefaultAccountId(conn, tx, id, !nextIsInvestmentSql)
                : defaultAccountId;

            if (convertingInvestment || changingCurrency || prospectiveDefaultAccountId != defaultAccountId)
            {
                using var txCheck = conn.CreateCommand();
                txCheck.Transaction = tx;
                txCheck.CommandText = @"
                    SELECT EXISTS(
                        SELECT 1 FROM BudgetTransactions
                        WHERE AccountId=$id
                           OR TransferToAccountId=$id
                           OR (AccountId IS NULL AND ($id=$defaultAccountId OR $defaultChanged=1))
                    )";
                txCheck.Parameters.AddWithValue("$id", id);
                txCheck.Parameters.AddWithValue("$defaultAccountId", defaultAccountId);
                txCheck.Parameters.AddWithValue("$defaultChanged", prospectiveDefaultAccountId != defaultAccountId ? 1 : 0);
                if (Convert.ToInt64(txCheck.ExecuteScalar()) != 0)
                {
                    if (convertingInvestment)
                        throw new ArgumentException("Cannot convert an account with existing transactions to or from an investment account.");
                    if (changingCurrency)
                        throw new ArgumentException("Cannot change currency on an account with existing transactions.");
                    // Defensive assertion: with IsInvestmentTypeSql matching SQLite's trim, the two
                    // branches above cover every reachable default change. Kept so a future
                    // divergence fails loudly instead of silently reassigning legacy rows.
                    throw new ArgumentException("Cannot update this account because it would reassign legacy transactions without an account.");
                }
            }
        }

        cmd.CommandText = $"UPDATE BudgetAccounts SET {string.Join(", ", sets)} WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        var ok = cmd.ExecuteNonQuery() > 0;
        tx.Commit();
        if (ok) Audit(actor, "account", id, "update");
        return ok;
    }

    private static void PinNullTransactionsToAccount(
        SqliteConnection conn, SqliteTransaction tx, int accountId, ulong actor)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE BudgetTransactions SET AccountId=$accountId WHERE AccountId IS NULL";
        cmd.Parameters.AddWithValue("$accountId", accountId);
        var moved = cmd.ExecuteNonQuery();
        if (moved > 0)
        {
            AuditInTransaction(
                conn, tx, actor, "account", accountId, "pin_legacy_rows",
                new { accountId, rowCount = moved });
        }
    }

    // ——— Tags ———

    public List<string> GetAllTags()
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Name FROM BudgetTags ORDER BY Name";
        var list = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    }

    // ——— Audit ———

    public List<BudgetAuditEntryModel> GetAuditLog(int limit = 100)
    {
        limit = Math.Clamp(limit, 1, 500);
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT Id, EntityType, EntityId, ActorUserId, Action, DataJson, CreatedAt
            FROM BudgetAuditLog ORDER BY Id DESC LIMIT $lim";
        cmd.Parameters.AddWithValue("$lim", limit);
        var list = new List<BudgetAuditEntryModel>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new BudgetAuditEntryModel
            {
                Id = reader.GetInt32(0),
                EntityType = reader.GetString(1),
                EntityId = reader.GetInt32(2),
                ActorUserId = (ulong)reader.GetInt64(3),
                Action = reader.GetString(4),
                DataJson = reader.IsDBNull(5) ? null : reader.GetString(5),
                CreatedAt = reader.GetString(6)
            });
        }

        return list;
    }

    // ——— Recurring ———

    public List<BudgetRecurringModel> GetRecurring(bool activeOnly = true)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT Id, Amount, AmountInput, CategoryId, SpentByUserId, Cadence, NextRunDate,
                   Note, Merchant, Type, IsActive, AccountId
            FROM BudgetRecurring" + (activeOnly ? " WHERE IsActive=1" : "") + " ORDER BY NextRunDate";
        var list = new List<BudgetRecurringModel>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new BudgetRecurringModel
            {
                Id = reader.GetInt32(0),
                Amount = reader.GetDouble(1),
                AmountInput = reader.IsDBNull(2) ? null : reader.GetString(2),
                CategoryId = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                SpentByUserId = (ulong)reader.GetInt64(4),
                Cadence = reader.GetString(5),
                NextRunDate = reader.GetString(6),
                Note = reader.IsDBNull(7) ? null : reader.GetString(7),
                Merchant = reader.IsDBNull(8) ? null : reader.GetString(8),
                Type = reader.GetString(9),
                IsActive = reader.GetInt64(10) != 0,
                AccountId = reader.IsDBNull(11) ? null : reader.GetInt32(11)
            });
        }

        return list;
    }

    public int CreateRecurring(
        string amountInput,
        int? categoryId,
        ulong spentByUserId,
        string cadence,
        string nextRunDate,
        string type,
        string? note,
        string? merchant,
        int? accountId,
        ulong actor)
    {
        // A rule that can never post would otherwise be stored and fail on every tick.
        type = NormalizeRecurringType(type);
        if (!TryEvaluateAmount(amountInput, out var amount) || amount <= 0)
            throw new ArgumentException("Amount must be a positive number.");
        using var conn = _db.GetConnection();
        conn.Open();
        if (accountId is > 0)
            EnsureNotInvestmentTarget(conn, null, accountId.Value, type);
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO BudgetRecurring
            (Amount, AmountInput, CategoryId, SpentByUserId, Cadence, NextRunDate, Note, Merchant, Type, AccountId)
            VALUES ($amt, $input, $cat, $user, $cad, $next, $note, $merchant, $type, $acc)";
        cmd.Parameters.AddWithValue("$amt", amount);
        cmd.Parameters.AddWithValue("$input", amountInput);
        cmd.Parameters.AddWithValue("$cat", (object?)categoryId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$user", (long)spentByUserId);
        cmd.Parameters.AddWithValue("$cad", cadence);
        cmd.Parameters.AddWithValue("$next", nextRunDate);
        cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$merchant", (object?)merchant ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$type", type);
        cmd.Parameters.AddWithValue("$acc", (object?)accountId ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        var id = ReadLastId(conn);
        Audit(actor, "recurring", id, "create");
        return id;
    }

    /// <summary>Recurring rules post plain expenses or income; reimbursements need share payments and transfers need two accounts.</summary>
    private static string NormalizeRecurringType(string? type)
    {
        var t = (type ?? "").Trim().ToLowerInvariant();
        if (t is "expense" or "income")
            return t;
        throw new ArgumentException("Recurring type must be expense or income.");
    }

    /// <summary>Actor recorded in <c>BudgetAuditLog</c> for rows the system creates on a schedule.</summary>
    internal const ulong SystemActorId = 0;

    /// <summary>
    /// Charges every active rule whose <c>NextRunDate</c> has arrived, one occurrence per rule per call.
    /// Each occurrence is its own atomic unit (see <see cref="ProcessRecurringOccurrence"/>); a rule
    /// that fails is logged and skipped so it cannot block the others.
    /// </summary>
    public void ProcessDueRecurring()
    {
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        foreach (var r in GetRecurring(true))
        {
            if (string.Compare(r.NextRunDate, today, StringComparison.Ordinal) > 0)
                continue;

            try
            {
                ProcessRecurringOccurrence(r.Id, r.NextRunDate, today);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HomeBot Budget] Recurring rule {r.Id} skipped: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Posts one due occurrence of a recurring rule. The transaction row, its balance effect, the
    /// audit row and the <c>NextRunDate</c> advance share one <c>BEGIN IMMEDIATE</c> transaction, so a
    /// crash leaves either all of it or none of it.
    /// <para>
    /// Idempotency key is (rule id, expected due date): the rule is re-read under the write lock and
    /// only charged if it is still active and still due on <paramref name="expectedDueDate"/>; the
    /// advance is a compare-and-set on that same date. A retry, an overlapping run, or a second call
    /// after a partial failure therefore finds the rule already advanced and charges nothing.
    /// </para>
    /// <para>
    /// This is system-generated: it writes no <c>ActionLog</c> row, so it can never become a person's
    /// "latest action" for Undo. It does write a <c>BudgetAuditLog</c> row (actor
    /// <see cref="SystemActorId"/>) because that table is a history record, not an undo stack.
    /// </para>
    /// </summary>
    /// <returns>True when a charge was posted; false when the occurrence was no longer due/active.</returns>
    private bool ProcessRecurringOccurrence(int ruleId, string expectedDueDate, string today)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var tx = conn.BeginTransaction(deferred: false);

        var rule = LoadRecurringForRun(conn, tx, ruleId);
        if (rule == null || !string.Equals(rule.NextRunDate, expectedDueDate, StringComparison.Ordinal))
            return false;
        if (string.Compare(rule.NextRunDate, today, StringComparison.Ordinal) > 0)
            return false;

        var amountInput = rule.AmountInput ?? rule.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string ruleType;
        string? invalidReason = null;
        try
        {
            ruleType = NormalizeRecurringType(rule.Type);
        }
        catch (ArgumentException)
        {
            ruleType = rule.Type;
            invalidReason = $"type '{rule.Type}' is not expense or income";
        }

        var amount = EvaluateAmount(amountInput);
        if (invalidReason == null && amount <= 0)
            invalidReason = $"amount '{amountInput}' is not a positive number";

        var accId = IsIncomeLikeType(ruleType)
            ? rule.AccountId ?? FindDefaultDepositAccountId(conn) ?? GetDefaultAccountId(conn)
            : rule.AccountId ?? GetDefaultAccountId(conn);
        // A rule pointed at an investment account (e.g. the account was retyped after the rule was
        // made) can never post; turn it off instead of failing on every tick.
        if (invalidReason == null && IsInvestmentAccount(conn, tx, accId))
            invalidReason = "its account is an investment account";

        if (invalidReason != null)
        {
            // A rule that can never post would fail on every tick and never advance. Turn it off
            // (visible in the rules list and the audit log) and charge nothing; it can be fixed
            // and re-enabled by editing it.
            using (var off = conn.CreateCommand())
            {
                off.Transaction = tx;
                off.CommandText = "UPDATE BudgetRecurring SET IsActive=0 WHERE Id=$id AND IsActive=1";
                off.Parameters.AddWithValue("$id", ruleId);
                off.ExecuteNonQuery();
            }

            AuditInTransaction(conn, tx, SystemActorId, "recurring", ruleId, "deactivated_invalid",
                new { reason = invalidReason, dueDate = expectedDueDate });
            tx.Commit();
            Console.WriteLine($"[HomeBot Budget] Recurring rule {ruleId} deactivated, nothing charged: {invalidReason}.");
            return false;
        }

        var categoryId = rule.CategoryId ?? ResolveCategoryFromRules(rule.Merchant, rule.Note);

        var transactionId = InsertTransactionRows(
            conn, tx, ruleType, amount, amountInput, categoryId, rule.SpentByUserId, accId,
            rule.Note, null, rule.Merchant, today, false, "USD", 1, null, null, null, null);

        if (!DateTime.TryParse(rule.NextRunDate, out var next))
            next = DateTime.UtcNow;
        next = AddCadence(next, rule.Cadence);

        using (var advance = conn.CreateCommand())
        {
            advance.Transaction = tx;
            advance.CommandText = @"
                UPDATE BudgetRecurring SET NextRunDate=$next
                WHERE Id=$id AND IsActive=1 AND NextRunDate=$expected";
            advance.Parameters.AddWithValue("$next", next.ToString("yyyy-MM-dd"));
            advance.Parameters.AddWithValue("$id", ruleId);
            advance.Parameters.AddWithValue("$expected", expectedDueDate);
            if (advance.ExecuteNonQuery() != 1)
                throw new BudgetConflictException(
                    $"Recurring rule {ruleId} changed while its {expectedDueDate} occurrence was being posted.");
        }

        AuditInTransaction(conn, tx, SystemActorId, "transaction", transactionId, "recurring_create",
            new { recurringId = ruleId, dueDate = expectedDueDate });

        tx.Commit();
        return true;
    }

    private static BudgetRecurringModel? LoadRecurringForRun(SqliteConnection conn, SqliteTransaction tx, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            SELECT Id, Amount, AmountInput, CategoryId, SpentByUserId, Cadence, NextRunDate,
                   Note, Merchant, Type, IsActive, AccountId
            FROM BudgetRecurring WHERE Id=$id AND IsActive=1";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new BudgetRecurringModel
        {
            Id = reader.GetInt32(0),
            Amount = reader.GetDouble(1),
            AmountInput = reader.IsDBNull(2) ? null : reader.GetString(2),
            CategoryId = reader.IsDBNull(3) ? null : reader.GetInt32(3),
            SpentByUserId = (ulong)reader.GetInt64(4),
            Cadence = reader.GetString(5),
            NextRunDate = reader.GetString(6),
            Note = reader.IsDBNull(7) ? null : reader.GetString(7),
            Merchant = reader.IsDBNull(8) ? null : reader.GetString(8),
            Type = reader.GetString(9),
            IsActive = reader.GetInt64(10) != 0,
            AccountId = reader.IsDBNull(11) ? null : reader.GetInt32(11)
        };
    }

    /// <summary><see cref="Audit"/> on the caller's transaction (no second connection, no lock wait).</summary>
    private static void AuditInTransaction(
        SqliteConnection conn, SqliteTransaction tx, ulong actor, string entityType, int entityId,
        string action, object? data = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO BudgetAuditLog (EntityType, EntityId, ActorUserId, Action, DataJson)
            VALUES ($t, $id, $actor, $action, $json)";
        cmd.Parameters.AddWithValue("$t", entityType);
        cmd.Parameters.AddWithValue("$id", entityId);
        cmd.Parameters.AddWithValue("$actor", (long)actor);
        cmd.Parameters.AddWithValue("$action", action);
        cmd.Parameters.AddWithValue("$json", data == null ? DBNull.Value : JsonSerializer.Serialize(data));
        cmd.ExecuteNonQuery();
    }

    private static DateTime AddCadence(DateTime next, string cadence) => cadence switch
    {
        "weekly" => next.AddDays(7),
        "yearly" => next.AddYears(1),
        _ => next.AddMonths(1)
    };

    private static string ClampNextRunDate(string nextRunDate, string cadence)
    {
        if (!DateTime.TryParse(nextRunDate, out var next))
            return nextRunDate;
        var today = DateTime.UtcNow.Date;
        var cad = (cadence ?? "monthly").Trim().ToLowerInvariant();
        var guard = 0;
        while (next.Date < today && guard++ < 2400)
            next = AddCadence(next, cad);
        if (next.Date < today)
            next = today;
        return next.ToString("yyyy-MM-dd");
    }

    // ——— Bills ———

    public List<BudgetBillModel> GetBills(bool activeOnly = true)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT Id, Name, AmountEstimate, DueDay, CategoryId, CalendarItemId, IsActive, Color
            FROM BudgetBills" + (activeOnly ? " WHERE IsActive=1" : "") + " ORDER BY DueDay, Name";
        var list = new List<BudgetBillModel>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new BudgetBillModel
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                AmountEstimate = reader.GetDouble(2),
                DueDay = reader.GetInt32(3),
                CategoryId = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                CalendarItemId = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                IsActive = reader.GetInt64(6) != 0,
                Color = reader.IsDBNull(7) ? null : reader.GetString(7)
            });
        }

        return list;
    }

    public int CreateBill(string name, double amountEstimate, int dueDay, int? categoryId, int? calendarItemId, ulong actor,
        string? color = null)
    {
        dueDay = Math.Clamp(dueDay, 1, 28);
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO BudgetBills (Name, AmountEstimate, DueDay, CategoryId, CalendarItemId, Color)
            VALUES ($n, $amt, $day, $cat, $cal, $color)";
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$amt", amountEstimate);
        cmd.Parameters.AddWithValue("$day", dueDay);
        cmd.Parameters.AddWithValue("$cat", DbCategoryId(categoryId));
        cmd.Parameters.AddWithValue("$cal", (object?)calendarItemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$color", DbColor(color));
        cmd.ExecuteNonQuery();
        var id = ReadLastId(conn);
        Audit(actor, "bill", id, "create");
        return id;
    }

    public bool UpdateBill(int id, string? name, double? amountEstimate, int? dueDay, int? categoryId, ulong actor,
        string? color = null, bool applyColor = false)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var sets = new List<string>();
        var cmd = conn.CreateCommand();
        if (name != null)
        {
            sets.Add("Name=$n");
            cmd.Parameters.AddWithValue("$n", name.Trim());
        }
        if (amountEstimate.HasValue)
        {
            sets.Add("AmountEstimate=$amt");
            cmd.Parameters.AddWithValue("$amt", amountEstimate.Value);
        }
        if (dueDay.HasValue)
        {
            sets.Add("DueDay=$day");
            cmd.Parameters.AddWithValue("$day", Math.Clamp(dueDay.Value, 1, 28));
        }
        if (categoryId.HasValue)
        {
            sets.Add("CategoryId=$cat");
            cmd.Parameters.AddWithValue("$cat", DbCategoryId(categoryId));
        }
        if (applyColor)
        {
            sets.Add("Color=$color");
            cmd.Parameters.AddWithValue("$color", DbColor(color));
        }
        if (sets.Count == 0) return false;
        cmd.CommandText = $"UPDATE BudgetBills SET {string.Join(", ", sets)} WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        var ok = cmd.ExecuteNonQuery() > 0;
        if (ok) Audit(actor, "bill", id, "update");
        return ok;
    }

    public bool SetBillCalendarItem(int id, int? calendarItemId, ulong actor)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE BudgetBills SET CalendarItemId=$cal WHERE Id=$id";
        cmd.Parameters.AddWithValue("$cal", (object?)calendarItemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", id);
        var ok = cmd.ExecuteNonQuery() > 0;
        if (ok) Audit(actor, "bill", id, calendarItemId.HasValue ? "link_calendar" : "unlink_calendar");
        return ok;
    }

    public bool SetBillActive(int id, bool isActive, ulong actor)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE BudgetBills SET IsActive=$a WHERE Id=$id";
        cmd.Parameters.AddWithValue("$a", isActive ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", id);
        var ok = cmd.ExecuteNonQuery() > 0;
        if (ok) Audit(actor, "bill", id, isActive ? "activate" : "deactivate");
        return ok;
    }

    public bool UpdateRecurring(
        int id,
        string? amountInput,
        int? categoryId,
        ulong? spentByUserId,
        string? cadence,
        string? nextRunDate,
        string? type,
        string? note,
        string? merchant,
        ulong actor,
        int? accountId = null,
        bool applyAccountId = false)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        if (applyAccountId && accountId is > 0)
            EnsureNotInvestmentTarget(conn, null, accountId.Value, "expense");
        var sets = new List<string>();
        var cmd = conn.CreateCommand();
        if (!string.IsNullOrWhiteSpace(amountInput))
        {
            if (!TryEvaluateAmount(amountInput, out var amt) || amt <= 0)
                throw new ArgumentException("Amount must be a positive number.");
            sets.Add("Amount=$amt");
            sets.Add("AmountInput=$input");
            cmd.Parameters.AddWithValue("$amt", amt);
            cmd.Parameters.AddWithValue("$input", amountInput);
        }
        if (categoryId.HasValue)
        {
            sets.Add("CategoryId=$cat");
            cmd.Parameters.AddWithValue("$cat", DbCategoryId(categoryId));
        }
        if (spentByUserId.HasValue)
        {
            sets.Add("SpentByUserId=$user");
            cmd.Parameters.AddWithValue("$user", (long)spentByUserId.Value);
        }
        string? normalizedCadence = null;
        if (cadence != null)
        {
            normalizedCadence = cadence.Trim().ToLowerInvariant();
            if (normalizedCadence is not ("weekly" or "monthly" or "yearly"))
                normalizedCadence = "monthly";
            sets.Add("Cadence=$cad");
            cmd.Parameters.AddWithValue("$cad", normalizedCadence);
        }
        if (nextRunDate != null)
        {
            var cadForNext = normalizedCadence;
            if (string.IsNullOrWhiteSpace(cadForNext))
            {
                var read = conn.CreateCommand();
                read.CommandText = "SELECT Cadence FROM BudgetRecurring WHERE Id=$id";
                read.Parameters.AddWithValue("$id", id);
                cadForNext = read.ExecuteScalar() as string ?? "monthly";
            }
            sets.Add("NextRunDate=$next");
            cmd.Parameters.AddWithValue("$next", ClampNextRunDate(nextRunDate, cadForNext));
        }
        if (type != null)
        {
            var t = type.Trim().ToLowerInvariant();
            if (t is not ("expense" or "income"))
                t = "expense";
            sets.Add("Type=$type");
            cmd.Parameters.AddWithValue("$type", t);
        }
        if (note != null)
        {
            sets.Add("Note=$note");
            cmd.Parameters.AddWithValue("$note", note);
        }
        if (merchant != null)
        {
            sets.Add("Merchant=$merchant");
            cmd.Parameters.AddWithValue("$merchant", merchant);
        }
        if (applyAccountId)
        {
            sets.Add("AccountId=$acc");
            cmd.Parameters.AddWithValue("$acc", DbAccountId(accountId));
        }
        if (sets.Count == 0) return false;

        cmd.CommandText = $"UPDATE BudgetRecurring SET {string.Join(", ", sets)} WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        var ok = cmd.ExecuteNonQuery() > 0;
        if (ok) Audit(actor, "recurring", id, "update");
        return ok;
    }

    public bool SetRecurringActive(int id, bool isActive, ulong actor)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        string? cadence = null;
        string? nextRun = null;
        if (isActive)
        {
            var read = conn.CreateCommand();
            read.CommandText = "SELECT Cadence, NextRunDate FROM BudgetRecurring WHERE Id=$id";
            read.Parameters.AddWithValue("$id", id);
            using var reader = read.ExecuteReader();
            if (!reader.Read())
                return false;
            cadence = reader.GetString(0);
            nextRun = reader.GetString(1);
        }

        var cmd = conn.CreateCommand();
        if (isActive && DateTime.TryParse(nextRun, out _))
        {
            cmd.CommandText = "UPDATE BudgetRecurring SET IsActive=$a, NextRunDate=$d WHERE Id=$id";
            cmd.Parameters.AddWithValue("$d", ClampNextRunDate(nextRun!, cadence ?? "monthly"));
        }
        else
        {
            cmd.CommandText = "UPDATE BudgetRecurring SET IsActive=$a WHERE Id=$id";
        }
        cmd.Parameters.AddWithValue("$a", isActive ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", id);
        var ok = cmd.ExecuteNonQuery() > 0;
        if (ok) Audit(actor, "recurring", id, isActive ? "activate" : "deactivate");
        return ok;
    }

    public int MarkBillPaid(
        int billId,
        string amountInput,
        ulong spentByUserId,
        ulong actor,
        string? submitKey = null,
        bool collapseAccidentalDuplicate = false,
        Action<bool>? createdCallback = null)
    {
        var bills = GetBills(false);
        var bill = bills.FirstOrDefault(b => b.Id == billId)
                   ?? throw new InvalidOperationException("Bill not found.");
        return CreateTransaction(
            "expense",
            amountInput,
            bill.CategoryId,
            spentByUserId,
            DateTime.UtcNow.ToString("yyyy-MM-dd"),
            $"Bill: {bill.Name}",
            null,
            bill.Name,
            null,
            false,
            "USD",
            1,
            null,
            null,
            actor,
            submitKey: submitKey,
            collapseAccidentalDuplicate: collapseAccidentalDuplicate,
            createdCallback: createdCallback);
    }

    // ——— Exchange rates ———

    public List<BudgetExchangeRateModel> GetExchangeRates()
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT Id, FromCurrency, ToCurrency, Rate, EffectiveDate
            FROM BudgetExchangeRates ORDER BY EffectiveDate DESC, FromCurrency";
        var list = new List<BudgetExchangeRateModel>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new BudgetExchangeRateModel
            {
                Id = reader.GetInt32(0),
                FromCurrency = reader.GetString(1),
                ToCurrency = reader.GetString(2),
                Rate = reader.GetDouble(3),
                EffectiveDate = reader.GetString(4)
            });
        }

        return list;
    }

    public void SetExchangeRate(string from, string to, double rate, string effectiveDate, ulong actor)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO BudgetExchangeRates (FromCurrency, ToCurrency, Rate, EffectiveDate)
            VALUES ($f, $t, $r, $d)
            ON CONFLICT(FromCurrency, ToCurrency, EffectiveDate) DO UPDATE SET Rate=$r";
        cmd.Parameters.AddWithValue("$f", from.ToUpperInvariant());
        cmd.Parameters.AddWithValue("$t", to.ToUpperInvariant());
        cmd.Parameters.AddWithValue("$r", rate);
        cmd.Parameters.AddWithValue("$d", effectiveDate);
        cmd.ExecuteNonQuery();
        Audit(actor, "exchange_rate", 0, "set", new { from, to, rate });
    }

    public double ResolveExchangeRateToHome(string currency, string homeCurrency, string transactionDate)
    {
        currency = currency.ToUpperInvariant();
        homeCurrency = homeCurrency.ToUpperInvariant();
        if (currency == homeCurrency) return 1;

        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT Rate FROM BudgetExchangeRates
            WHERE FromCurrency=$f AND ToCurrency=$t AND EffectiveDate <= $d
            ORDER BY EffectiveDate DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$f", currency);
        cmd.Parameters.AddWithValue("$t", homeCurrency);
        cmd.Parameters.AddWithValue("$d", transactionDate);
        var v = cmd.ExecuteScalar();
        return v == null ? 1 : Convert.ToDouble(v);
    }

    // ——— Notifications & digest ———

    public int CountPendingNotifications(int billDueWithinDays = 3) =>
        CollectPendingNotifications(billDueWithinDays).Count;

    public List<BudgetNotificationItemModel> CollectPendingNotifications(int billDueWithinDays = 3)
    {
        var dismissed = GetDismissedNotificationKeys();
        var items = new List<BudgetNotificationItemModel>();
        var month = NormalizeMonth(null);
        foreach (var env in GetEnvelopes(month, null))
        {
            if (env.TargetAmount > 0 && env.PercentUsed >= 100)
            {
                var key = $"over_budget:{month}:{env.CategoryId}";
                if (dismissed.Contains(key)) continue;
                items.Add(new BudgetNotificationItemModel
                {
                    Key = key,
                    Kind = "over_budget",
                    Message = $"Over budget: {env.CategoryName} ({env.PercentUsed}% of ${env.TargetAmount:N2})"
                });
            }
            else if (env.TargetAmount > 0 && env.PercentUsed >= 85)
            {
                var key = $"pace_warning:{month}:{env.CategoryId}";
                if (dismissed.Contains(key)) continue;
                items.Add(new BudgetNotificationItemModel
                {
                    Key = key,
                    Kind = "pace_warning",
                    Message = $"Pace warning: {env.CategoryName} at {env.PercentUsed}% of envelope"
                });
            }
        }

        var today = DateTime.UtcNow.Day;
        foreach (var bill in GetBills(true))
        {
            var daysUntil = bill.DueDay >= today ? bill.DueDay - today : bill.DueDay + 28 - today;
            if (daysUntil <= billDueWithinDays)
            {
                var key = $"bill_due:{bill.Id}";
                if (dismissed.Contains(key)) continue;
                items.Add(new BudgetNotificationItemModel
                {
                    Key = key,
                    Kind = "bill_due",
                    Message = $"Bill due soon: {bill.Name} (day {bill.DueDay}, ~${bill.AmountEstimate:N2})"
                });
            }
        }

        var largeThreshold = ReadLargeExpenseThresholdUsd();
        if (largeThreshold > 0)
        {
            using var conn = _db.GetConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT Id, Amount, COALESCE(Merchant, ''), COALESCE(Note, '')
                FROM BudgetTransactions
                WHERE Type = 'expense' AND Amount >= $t
                  AND TransactionDate >= date('now', '-7 days')
                ORDER BY TransactionDate DESC, Id DESC
                LIMIT 5";
            cmd.Parameters.AddWithValue("$t", largeThreshold);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetInt32(0);
                var key = $"large_expense:{id}";
                if (dismissed.Contains(key)) continue;
                var amt = r.GetDouble(1);
                var merchant = r.GetString(2);
                var note = r.GetString(3);
                var label = !string.IsNullOrWhiteSpace(merchant) ? merchant : note;
                if (string.IsNullOrWhiteSpace(label)) label = "expense";
                items.Add(new BudgetNotificationItemModel
                {
                    Key = key,
                    Kind = "large_expense",
                    Message = $"Large expense #{id}: ${amt:N2} ({label.Trim()})"
                });
            }
        }

        return items;
    }

    public void DismissNotification(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO BudgetNotificationDismissals (NotificationKey, DismissedAt) VALUES ($k, $t)
            ON CONFLICT(NotificationKey) DO UPDATE SET DismissedAt=$t";
        cmd.Parameters.AddWithValue("$k", key.Trim());
        cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    private HashSet<string> GetDismissedNotificationKeys()
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT NotificationKey FROM BudgetNotificationDismissals";
        using var r = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read())
            set.Add(r.GetString(0));
        return set;
    }

    private static double ReadLargeExpenseThresholdUsd()
    {
        var raw = Environment.GetEnvironmentVariable("HOMEBOT_BUDGET_LARGE_EXPENSE_USD");
        if (string.IsNullOrWhiteSpace(raw))
            return 250;
        return double.TryParse(raw, out var v) && v > 0 ? v : 0;
    }

    public string BuildDigestText(bool monthly = false)
    {
        var month = NormalizeMonth(null);
        var summary = GetMonthSummary(month, null, null, null);
        var sb = new StringBuilder();
        sb.AppendLine(monthly ? "📊 **Monthly budget digest**" : "📊 **Weekly budget digest**");
        sb.AppendLine($"Income: ${summary.TotalIncome:N2} | Expenses: ${summary.TotalExpenses:N2} | Net: ${summary.Net:N2}");
        sb.AppendLine("**Top categories:**");
        foreach (var s in GetSummaryByCategory(month, null, null).Take(5))
            sb.AppendLine($"• {s.Label}: ${s.Total:N2} ({s.Percent}%)");
        var goals = GetGoals();
        if (goals.Count > 0)
        {
            sb.AppendLine("**Savings goals:**");
            foreach (var g in goals.Take(5))
                sb.AppendLine($"• {g.Name}: ${g.CurrentAmount:N2} / ${g.TargetAmount:N2} ({g.PercentComplete:0}%)");
        }
        foreach (var n in CollectPendingNotifications())
            sb.AppendLine($"⚠️ {n.Message}");
        return sb.ToString();
    }

    public bool ShouldSendNotification(string key, TimeSpan minInterval)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT LastSentAt FROM BudgetNotificationLog WHERE NotificationKey=$k";
        cmd.Parameters.AddWithValue("$k", key);
        var v = cmd.ExecuteScalar();
        if (v == null) return true;
        if (!DateTime.TryParse(v.ToString(), out var last)) return true;
        return DateTime.UtcNow - last.ToUniversalTime() >= minInterval;
    }

    public void MarkNotificationSent(string key)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO BudgetNotificationLog (NotificationKey, LastSentAt) VALUES ($k, $t)
            ON CONFLICT(NotificationKey) DO UPDATE SET LastSentAt=$t";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }
}
