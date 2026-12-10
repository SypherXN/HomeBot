using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

public partial class BudgetService
{
    public BudgetMonthSummaryModel GetMonthSummary(string? month, ulong? spentByUserId, int? categoryId, string? scope)
    {
        var m = NormalizeMonth(month);
        var rows = FilterExpenseIncomeRows(m, spentByUserId, categoryId, scope);
        var income = BudgetMoney.Sum(rows.Where(r => r.Type == "income"), r => r.HomeAmount);
        var expenses = BudgetMoney.Sum(rows.Where(r => r.Type == "expense"), r => r.HomeAmount);
        var (invested, investmentBalance) = GetInvestmentMonthFlow(m);
        return new BudgetMonthSummaryModel
        {
            Month = m,
            TotalIncome = income,
            TotalExpenses = expenses,
            Net = BudgetMoney.Round(income - expenses),
            InvestedThisMonth = invested,
            InvestmentBalance = investmentBalance
        };
    }

    /// <summary>
    /// Which rows a summary slices: "expense" (default, also for null/blank) or "income".
    /// Reimbursements and transfers are in neither, so they never show as spend or income.
    /// </summary>
    internal static string NormalizeSummaryKind(string? kind)
    {
        var k = (kind ?? "").Trim().ToLowerInvariant();
        if (k.Length == 0 || k == "expense")
            return "expense";
        if (k == "income")
            return "income";
        throw new ArgumentException("kind must be expense or income.");
    }

    public List<BudgetSummarySliceModel> GetSummaryByCategory(
        string? month, ulong? spentByUserId, string? scope, string? kind = null) =>
        GetSummaryByCategory(month, spentByUserId, scope, kind, data: null);

    private List<BudgetSummarySliceModel> GetSummaryByCategory(
        string? month, ulong? spentByUserId, string? scope, string? kind, ReportData? data)
    {
        var m = NormalizeMonth(month);
        var rowType = NormalizeSummaryKind(kind);
        var groups = FilterExpenseIncomeRows(m, spentByUserId, null, scope, data)
            .Where(r => r.Type == rowType)
            .GroupBy(r => (r.CategoryId, r.CategoryLabel))
            .Select(g => new { g.Key.CategoryId, g.Key.CategoryLabel, Total = BudgetMoney.Sum(g, x => x.HomeAmount) })
            .Where(x => x.Total > 0)
            .OrderByDescending(x => x.Total)
            .ToList();

        // Largest-remainder shares: the slices always total exactly 100.0.
        var percents = BudgetMoney.AllocatePercents(groups.Select(x => x.Total).ToList());
        return groups.Select((g, i) => new BudgetSummarySliceModel
        {
            Key = g.CategoryId?.ToString() ?? "0",
            Label = g.CategoryLabel ?? "Uncategorized",
            Total = g.Total,
            Percent = percents[i]
        }).ToList();
    }

    public List<BudgetSummarySliceModel> GetSummaryByUser(
        string? month, int? categoryId, string? scope, string? kind = null) =>
        GetSummaryByUser(month, categoryId, scope, kind, data: null);

    private List<BudgetSummarySliceModel> GetSummaryByUser(
        string? month, int? categoryId, string? scope, string? kind, ReportData? data)
    {
        var m = NormalizeMonth(month);
        var rowType = NormalizeSummaryKind(kind);
        var groups = FilterExpenseIncomeRows(m, null, categoryId, scope, data)
            .Where(r => r.Type == rowType)
            .GroupBy(r => r.SpentByUserId)
            .Select(g => new
            {
                UserId = g.Key,
                Total = BudgetMoney.Sum(g, x => x.HomeAmount)
            })
            .Where(x => x.Total > 0)
            .OrderByDescending(x => x.Total)
            .ToList();

        var percents = BudgetMoney.AllocatePercents(groups.Select(x => x.Total).ToList());
        return groups.Select((g, i) => new BudgetSummarySliceModel
        {
            Key = g.UserId.ToString(),
            Label = HouseholdIdentity.MemberLabel(g.UserId),
            Total = g.Total,
            Percent = percents[i]
        }).ToList();
    }

    private sealed record ExpenseRow(
        string Type,
        int? CategoryId,
        string? CategoryLabel,
        ulong SpentByUserId,
        double HomeAmount);

    private sealed record ReportData(
        Dictionary<int, string> Categories,
        List<BudgetTransactionListItemModel> Transactions,
        IReadOnlyDictionary<int, double> CostFactors);

    private ReportData LoadReportData()
    {
        var cats = GetCategories().ToDictionary(c => c.Id, c => c.Name);
        var allTx = LoadAllTransactions();
        var costFactors = BudgetAccountBalance.BuildAccountCostFactors(allTx);
        return new ReportData(cats, allTx, costFactors);
    }

    private List<ExpenseRow> FilterExpenseIncomeRows(
        string month, ulong? spentByUserId, int? categoryId, string? scope, ReportData? data = null)
    {
        _ = scope;
        data ??= LoadReportData();
        var cats = data.Categories;
        var costFactors = data.CostFactors;
        var list = new List<ExpenseRow>();
        foreach (var t in data.Transactions.Where(t => MonthContainsDate(month, t.TransactionDate)))
        {
            if (t.Type is not ("expense" or "income"))
                continue;

            if (t.Type == "expense" && TryShareKeepAndAwaiting(t, out var keep, out var awaiting))
            {
                var rate = t.ExchangeRateToHome;
                if (t.Splits.Count > 0)
                {
                    var scale = t.Amount > ShareMoneyEpsilon ? keep / t.Amount : 0;
                    foreach (var s in t.Splits)
                    {
                        var uid = s.SpentByUserId ?? t.SpentByUserId;
                        var cid = s.CategoryId ?? t.CategoryId;
                        var label = cid.HasValue && cats.TryGetValue(cid.Value, out var n) ? n : "Uncategorized";
                        AddFilteredExpenseRow(list, t.Type, cid, label, uid,
                            ExpenseHomeAmount(t, s.Amount * scale * rate, costFactors),
                            spentByUserId, categoryId);
                    }
                }
                else
                {
                    var label = t.CategoryName ?? "Uncategorized";
                    AddFilteredExpenseRow(list, t.Type, t.CategoryId, label, t.SpentByUserId,
                        ExpenseHomeAmount(t, keep * rate, costFactors),
                        spentByUserId, categoryId);
                }

                AddFilteredExpenseRow(list, t.Type, AwaitingRepaymentCategoryId, AwaitingRepaymentLabel,
                    t.SpentByUserId, ExpenseHomeAmount(t, awaiting * rate, costFactors),
                    spentByUserId, categoryId);
                continue;
            }

            if (t.Splits.Count > 0)
            {
                foreach (var s in t.Splits)
                {
                    var uid = s.SpentByUserId ?? t.SpentByUserId;
                    var cid = s.CategoryId ?? t.CategoryId;
                    var label = cid.HasValue && cats.TryGetValue(cid.Value, out var n) ? n : "Uncategorized";
                    AddFilteredExpenseRow(list, t.Type, cid, label, uid,
                        ExpenseHomeAmount(t, s.Amount * t.ExchangeRateToHome, costFactors),
                        spentByUserId, categoryId);
                }
            }
            else
            {
                var label = t.CategoryName ?? "Uncategorized";
                AddFilteredExpenseRow(list, t.Type, t.CategoryId, label, t.SpentByUserId,
                    ExpenseHomeAmount(t, t.Amount * t.ExchangeRateToHome, costFactors),
                    spentByUserId, categoryId);
            }
        }

        return list;
    }

    private static bool TryShareKeepAndAwaiting(BudgetTransactionListItemModel t, out double keep, out double awaiting)
    {
        keep = 0;
        awaiting = 0;
        var charges = t.ShareSummary?.Charges;
        if (charges is not { Count: > 0 })
            return false;

        awaiting = charges
            .Where(c => string.Equals(c.Status, "open", StringComparison.OrdinalIgnoreCase))
            .Sum(c => c.Remaining);
        var collected = charges.Sum(c => c.PaidAmount)
            + charges
                .Where(c => string.Equals(c.Status, "reimbursed", StringComparison.OrdinalIgnoreCase))
                .Sum(c => c.Remaining);
        keep = Math.Max(0, t.Amount - awaiting - collected);
        return true;
    }

    private static double ExpenseHomeAmount(
        BudgetTransactionListItemModel t,
        double homeAmount,
        IReadOnlyDictionary<int, double> costFactors) =>
        BudgetAccountBalance.ApplyExpenseCostFactor(t.Type, t.AccountId, homeAmount, costFactors);

    private static void AddFilteredExpenseRow(
        List<ExpenseRow> list,
        string type,
        int? categoryId,
        string? categoryLabel,
        ulong spentByUserId,
        double homeAmount,
        ulong? filterUser,
        int? filterCat)
    {
        if (homeAmount <= ShareMoneyEpsilon)
            return;
        if (filterUser is > 0 && spentByUserId != filterUser.Value)
            return;
        if (filterCat.HasValue && categoryId != filterCat)
            return;
        // The one rounding boundary for reports: each line is whole cents, so every total built
        // from these lines (month, category, user, envelope, tax) adds up to what is displayed.
        list.Add(new ExpenseRow(type, categoryId, categoryLabel, spentByUserId, BudgetMoney.Round(homeAmount)));
    }

    public List<BudgetEnvelopeModel> GetEnvelopes(string month, ulong? spentByUserId) =>
        GetEnvelopes(month, spentByUserId, data: null);

    private List<BudgetEnvelopeModel> GetEnvelopes(string month, ulong? spentByUserId, ReportData? data)
    {
        month = NormalizeMonth(month);
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT e.Id, e.Month, e.CategoryId, c.Name, e.TargetAmount, COALESCE(e.LeaveAmount, 0)
            FROM BudgetEnvelopes e
            JOIN BudgetCategories c ON c.Id = e.CategoryId
            WHERE e.Month=$m
            ORDER BY c.SortOrder, c.Name";
        cmd.Parameters.AddWithValue("$m", month);
        var rows = new List<(int Id, string Month, int CategoryId, string CategoryName, double Target, double LeaveAmount)>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add((
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetInt32(2),
                    reader.GetString(3),
                    reader.GetDouble(4),
                    reader.GetDouble(5)));
            }
        }

        if (rows.Count == 0)
            return new List<BudgetEnvelopeModel>();

        var actualByCategory = FilterExpenseIncomeRows(month, spentByUserId, null, null, data)
            .Where(r => r.Type == "expense" && r.CategoryId.HasValue)
            .GroupBy(r => r.CategoryId!.Value)
            .ToDictionary(g => g.Key, g => BudgetMoney.Sum(g, r => r.HomeAmount));

        var envelopes = new List<BudgetEnvelopeModel>(rows.Count);
        foreach (var r in rows)
        {
            var actual = actualByCategory.GetValueOrDefault(r.CategoryId);
            envelopes.Add(new BudgetEnvelopeModel
            {
                Id = r.Id,
                Month = r.Month,
                CategoryId = r.CategoryId,
                CategoryName = r.CategoryName,
                TargetAmount = r.Target,
                LeaveAmount = r.LeaveAmount,
                ActualAmount = actual,
                Remaining = BudgetMoney.Round(r.Target - actual),
                PercentUsed = r.Target > 0 ? Math.Round(actual / r.Target * 100, 1) : 0
            });
        }

        return envelopes;
    }

    public void SetEnvelope(string month, int categoryId, double targetAmount, ulong actor, double leaveAmount = 0)
    {
        month = NormalizeMonth(month);
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO BudgetEnvelopes (Month, CategoryId, TargetAmount, LeaveAmount)
            VALUES ($m, $c, $t, $leave)
            ON CONFLICT(Month, CategoryId) DO UPDATE SET TargetAmount=$t, LeaveAmount=$leave";
        cmd.Parameters.AddWithValue("$m", month);
        cmd.Parameters.AddWithValue("$c", categoryId);
        cmd.Parameters.AddWithValue("$t", targetAmount);
        cmd.Parameters.AddWithValue("$leave", leaveAmount);
        cmd.ExecuteNonQuery();
        Audit(actor, "envelope", categoryId, "set", new { month, targetAmount, leaveAmount });
    }

    public List<BudgetGoalModel> GetGoals()
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT Id, Name, TargetAmount, CurrentAmount, TargetDate, CategoryId, Color
            FROM BudgetGoals ORDER BY Id";
        var list = new List<BudgetGoalModel>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var target = reader.GetDouble(2);
            var current = reader.GetDouble(3);
            list.Add(new BudgetGoalModel
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                TargetAmount = target,
                CurrentAmount = current,
                TargetDate = reader.IsDBNull(4) ? null : reader.GetString(4),
                CategoryId = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                Color = reader.IsDBNull(6) ? null : reader.GetString(6),
                PercentComplete = target > 0 ? Math.Round(current / target * 100, 1) : 0
            });
        }

        return list;
    }

    public int CreateGoal(string name, double targetAmount, double currentAmount, string? targetDate, int? categoryId, ulong actor,
        string? color = null)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO BudgetGoals (Name, TargetAmount, CurrentAmount, TargetDate, CategoryId, Color)
            VALUES ($n, $target, $cur, $date, $cat, $color)";
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$target", targetAmount);
        cmd.Parameters.AddWithValue("$cur", currentAmount);
        cmd.Parameters.AddWithValue("$date", (object?)targetDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cat", DbCategoryId(categoryId));
        cmd.Parameters.AddWithValue("$color", DbColor(color));
        cmd.ExecuteNonQuery();
        var id = ReadLastId(conn);
        Audit(actor, "goal", id, "create");
        return id;
    }

    public bool UpdateGoal(int id, string? name, double? targetAmount, double? currentAmount, string? targetDate, int? categoryId,
        ulong actor, string? color = null, bool applyColor = false)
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
        if (targetAmount.HasValue)
        {
            sets.Add("TargetAmount=$t");
            cmd.Parameters.AddWithValue("$t", targetAmount.Value);
        }
        if (currentAmount.HasValue)
        {
            sets.Add("CurrentAmount=$c");
            cmd.Parameters.AddWithValue("$c", currentAmount.Value);
        }
        if (targetDate != null)
        {
            sets.Add("TargetDate=$d");
            cmd.Parameters.AddWithValue("$d", string.IsNullOrWhiteSpace(targetDate) ? DBNull.Value : targetDate);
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
        cmd.CommandText = $"UPDATE BudgetGoals SET {string.Join(", ", sets)} WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        var ok = cmd.ExecuteNonQuery() > 0;
        if (ok) Audit(actor, "goal", id, "update");
        return ok;
    }

    public bool DeleteGoal(int id, ulong actor)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM BudgetGoals WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        var ok = cmd.ExecuteNonQuery() > 0;
        if (ok) Audit(actor, "goal", id, "delete");
        return ok;
    }

    public BudgetIncomePlanModel GetIncomePlan(string? month)
    {
        month = NormalizeMonth(month);
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT PlannedAmount FROM BudgetIncomePlan WHERE Month=$m";
        cmd.Parameters.AddWithValue("$m", month);
        var planned = cmd.ExecuteScalar();
        var plannedAmt = planned == null ? 0 : Convert.ToDouble(planned);
        var allocated = BudgetMoney.Sum(GetEnvelopes(month, null), e => e.TargetAmount);
        return new BudgetIncomePlanModel
        {
            Month = month,
            PlannedAmount = plannedAmt,
            AllocatedEnvelopes = allocated,
            AvailableToBudget = BudgetMoney.Round(plannedAmt - allocated)
        };
    }

    public void SetIncomePlan(string month, double plannedAmount, ulong actor)
    {
        month = NormalizeMonth(month);
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO BudgetIncomePlan (Month, PlannedAmount) VALUES ($m, $p)
            ON CONFLICT(Month) DO UPDATE SET PlannedAmount=$p";
        cmd.Parameters.AddWithValue("$m", month);
        cmd.Parameters.AddWithValue("$p", plannedAmount);
        cmd.ExecuteNonQuery();
        Audit(actor, "income_plan", 0, "set", new { month, plannedAmount });
    }

    public List<BudgetForecastCategoryModel> GetForecast(string? month)
    {
        month = NormalizeMonth(month);
        var today = DateTime.UtcNow;
        var parts = month.Split('-');
        var year = int.Parse(parts[0]);
        var mon = int.Parse(parts[1]);
        var daysInMonth = DateTime.DaysInMonth(year, mon);
        var dayOfMonth = today.Year == year && today.Month == mon ? today.Day : daysInMonth;
        var factor = dayOfMonth > 0 ? (double)daysInMonth / dayOfMonth : 1;

        var data = LoadReportData();
        var envelopes = GetEnvelopes(month, null, data).ToDictionary(e => e.CategoryId);
        var byCat = GetSummaryByCategory(month, null, null, null, data);
        return byCat.Select(s =>
        {
            var catId = int.TryParse(s.Key, out var id) ? id : 0;
            envelopes.TryGetValue(catId, out var env);
            return new BudgetForecastCategoryModel
            {
                CategoryId = catId,
                CategoryName = s.Label,
                MonthToDate = s.Total,
                ProjectedMonthEnd = BudgetMoney.Round(s.Total * factor),
                EnvelopeTarget = env?.TargetAmount
            };
        }).ToList();
    }

    public List<BudgetTrendPointModel> GetTrends(int months, string groupBy)
    {
        months = Math.Clamp(months, 1, 36);
        var end = DateTime.UtcNow;
        var start = end.AddMonths(-months + 1);
        var data = LoadReportData();
        var points = new List<BudgetTrendPointModel>();

        for (var d = new DateTime(start.Year, start.Month, 1, 0, 0, 0, DateTimeKind.Utc);
             d <= end;
             d = d.AddMonths(1))
        {
            var m = d.ToString("yyyy-MM");
            if (groupBy == "user")
            {
                foreach (var slice in GetSummaryByUser(m, null, null, null, data))
                {
                    points.Add(new BudgetTrendPointModel
                    {
                        Month = m,
                        Key = slice.Key,
                        Label = slice.Label,
                        Total = slice.Total
                    });
                }
            }
            else
            {
                foreach (var slice in GetSummaryByCategory(m, null, null, null, data))
                {
                    points.Add(new BudgetTrendPointModel
                    {
                        Month = m,
                        Key = slice.Key,
                        Label = slice.Label,
                        Total = slice.Total
                    });
                }
            }
        }

        return points;
    }

    public List<BudgetTaxSummaryLineModel> GetTaxSummary(int year)
    {
        var data = LoadReportData();
        var lines = new Dictionary<int, (string Name, double Total)>();
        foreach (var c in GetCategories().Where(c => c.IsTaxDeductible))
            lines[c.Id] = (c.Name, 0);

        for (var m = 1; m <= 12; m++)
        {
            var month = $"{year:D4}-{m:D2}";
            foreach (var row in FilterExpenseIncomeRows(month, null, null, null, data).Where(r => r.Type == "expense"))
            {
                if (!row.CategoryId.HasValue || !lines.ContainsKey(row.CategoryId.Value))
                    continue;
                var cur = lines[row.CategoryId.Value];
                lines[row.CategoryId.Value] = (cur.Name, BudgetMoney.Round(cur.Total + row.HomeAmount));
            }
        }

        return lines.Select(kv => new BudgetTaxSummaryLineModel
        {
            CategoryId = kv.Key,
            CategoryName = kv.Value.Name,
            Total = kv.Value.Total
        }).OrderByDescending(x => x.Total).ToList();
    }

    public string ExportCsv(string? fromDate, string? toDate)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Id,Type,Date,Amount,Currency,Category,SpentByUserId,Merchant,Note,Tags");
        foreach (var t in LoadAllTransactions().OrderBy(t => t.TransactionDate))
        {
            if (!string.IsNullOrWhiteSpace(fromDate) &&
                string.Compare(t.TransactionDate, fromDate, StringComparison.Ordinal) < 0)
                continue;
            if (!string.IsNullOrWhiteSpace(toDate) &&
                string.Compare(t.TransactionDate, toDate, StringComparison.Ordinal) > 0)
                continue;
            sb.AppendLine(string.Join(",",
                t.Id,
                CsvEscape(t.Type),
                CsvEscape(t.TransactionDate),
                t.Amount.ToString(CultureInfo.InvariantCulture),
                CsvEscape(t.Currency),
                CsvEscape(t.CategoryName ?? ""),
                t.SpentByUserId,
                CsvEscape(t.Merchant ?? ""),
                CsvEscape(t.Note ?? ""),
                CsvEscape(string.Join("|", t.Tags))));
        }

        return sb.ToString();
    }

    private sealed record CsvImportRow(
        int Line, string Type, string Date, string AmountInput, double Amount, string Currency, double Rate,
        int? CategoryId, ulong Spender, string? Merchant, string? Note, List<string> Tags);

    /// <summary>
    /// All-or-nothing CSV import. Every non-blank row is validated first (line numbers are physical
    /// file lines, header = line 1); a malformed row rejects the whole file with
    /// <see cref="BudgetCsvImportException"/> and nothing is written. Valid files are written in a
    /// single <c>BEGIN IMMEDIATE</c> transaction, so they commit together or not at all.
    /// Columns: Id,Type,Date,Amount,Currency,Category,SpentByUserId,Merchant,Note,Tags (as ExportCsv writes).
    /// Currency is stored with the transaction (rate resolved like a manual entry), Category must name
    /// an existing category, and Tags are stored. Only expense/income rows can be imported.
    /// </summary>
    public int ImportCsv(string csv, ulong defaultSpentBy, ulong actor)
    {
        var rows = ParseImportRows(csv ?? "", defaultSpentBy);
        if (rows.Count == 0) return 0;

        var ids = new List<int>(rows.Count);
        using (var conn = _db.GetConnection())
        {
            conn.Open();
            using var tx = conn.BeginTransaction(deferred: false);
            var expenseAccountId = GetDefaultAccountId(conn);
            var incomeAccountId = FindDefaultDepositAccountId(conn) ?? expenseAccountId;

            foreach (var row in rows)
            {
                var accountId = IsIncomeLikeType(row.Type) ? incomeAccountId : expenseAccountId;
                var id = InsertTransactionRows(
                    conn, tx, row.Type, row.Amount, row.AmountInput, row.CategoryId, row.Spender, accountId,
                    row.Note, null, row.Merchant, row.Date, false, row.Currency, row.Rate, null,
                    row.Tags.Count > 0 ? row.Tags : null, null, null);
                AuditInTransaction(conn, tx, actor, "transaction", id, "create");
                ids.Add(id);
            }

            tx.Commit();
        }

        // Same undo history an import always produced (one create entry per row), written only
        // after the rows are durably committed so a failed import never leaves undo entries.
        // The import is already committed at this point, so an undo-log failure must not fail the
        // response (there is no idempotency key; the user would retry and duplicate every row).
        foreach (var id in ids)
        {
            try
            {
                _undo.LogAction(actor, "create", "budget", id, "");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HomeBot Budget] Undo entry for imported transaction {id} not written: {ex.Message}");
            }
        }

        return ids.Count;
    }

    private List<CsvImportRow> ParseImportRows(string csv, ulong defaultSpentBy)
    {
        var lines = csv.TrimStart('﻿').Split('\n');
        var categories = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in GetCategories())
            categories.TryAdd(c.Name.Trim(), c.Id);
        var rules = GetCategorizeRules(activeOnly: true);
        var rates = new Dictionary<(string, string), double>();
        var rows = new List<CsvImportRow>();
        var headerSeen = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (!headerSeen)
            {
                headerSeen = true;
                continue;
            }

            var n = i + 1;
            if (line.Count(ch => ch == '"') % 2 != 0)
                throw new BudgetCsvImportException(n, "unbalanced quote.");
            var cols = ParseCsvLine(line);
            if (cols.Count < 4)
                throw new BudgetCsvImportException(n, $"expected at least 4 columns (Id,Type,Date,Amount) but found {cols.Count}.");

            var type = cols[1].Trim().ToLowerInvariant();
            if (type is not ("expense" or "income"))
                throw new BudgetCsvImportException(n, $"type '{cols[1].Trim()}' cannot be imported (only expense or income).");

            if (!DateTime.TryParse(cols[2].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                throw new BudgetCsvImportException(n, $"date '{cols[2].Trim()}' is not a valid date.");
            var date = dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var amountInput = cols[3].Trim();
            var amount = EvaluateAmount(amountInput);
            if (amount <= 0)
                throw new BudgetCsvImportException(n, $"amount '{amountInput}' must be a positive number.");

            var currency = cols.Count > 4 ? cols[4].Trim().ToUpperInvariant() : "";
            if (currency.Length == 0) currency = "USD";
            if (currency.Length != 3 || !currency.All(ch => ch is >= 'A' and <= 'Z'))
                throw new BudgetCsvImportException(n, $"currency '{cols[4].Trim()}' must be a 3-letter code.");
            double rate = 1;
            if (currency != "USD" && !rates.TryGetValue((currency, date), out rate))
            {
                rate = ResolveExchangeRateToHome(currency, "USD", date);
                rates[(currency, date)] = rate;
            }

            var merchant = cols.Count > 7 && cols[7].Trim().Length > 0 ? cols[7].Trim() : null;
            var note = cols.Count > 8 && cols[8].Trim().Length > 0 ? cols[8].Trim() : null;

            int? categoryId = null;
            var categoryName = cols.Count > 5 ? cols[5].Trim() : "";
            if (categoryName.Length > 0)
            {
                if (!categories.TryGetValue(categoryName, out var cid))
                    throw new BudgetCsvImportException(n, $"category '{categoryName}' does not exist.");
                categoryId = cid;
            }
            else
            {
                foreach (var rule in rules)
                {
                    var haystack = rule.MatchField == "note" ? note ?? "" : merchant ?? "";
                    if (haystack.Contains(rule.MatchContains, StringComparison.OrdinalIgnoreCase))
                    {
                        categoryId = rule.CategoryId;
                        break;
                    }
                }
            }

            var spender = defaultSpentBy;
            if (cols.Count > 6 && cols[6].Trim().Length > 0)
            {
                if (!ulong.TryParse(cols[6].Trim(), out spender))
                    throw new BudgetCsvImportException(n, $"SpentByUserId '{cols[6].Trim()}' is not a valid user id.");
            }

            var tags = cols.Count > 9
                ? cols[9].Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                : new List<string>();

            rows.Add(new CsvImportRow(
                n, type, date, amountInput, amount, currency, rate, categoryId, spender, merchant, note, tags));
        }

        return rows;
    }

    private static string CsvEscape(string s)
    {
        if (s.Contains(',') || s.Contains('"'))
            return $"\"{s.Replace("\"", "\"\"")}\"";
        return s;
    }

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var cur = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    cur.Append('"');
                    i++;
                }
                else inQuotes = !inQuotes;
            }
            else if (c == ',' && !inQuotes)
            {
                result.Add(cur.ToString());
                cur.Clear();
            }
            else cur.Append(c);
        }

        result.Add(cur.ToString());
        return result;
    }
}

/// <summary>A CSV import row was malformed; the whole import was rejected and nothing was written.</summary>
public sealed class BudgetCsvImportException : ArgumentException
{
    public int Line { get; }

    public BudgetCsvImportException(int line, string reason)
        : base($"CSV line {line}: {reason} Nothing was imported.")
    {
        Line = line;
    }
}
