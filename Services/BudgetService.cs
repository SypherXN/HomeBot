using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

/// <summary>
/// Household budgeting: categories, transactions, envelopes, goals, accounts, and reporting.
/// </summary>
public partial class BudgetService
{
    private readonly DatabaseService _db;
    private readonly UndoService _undo;

    public BudgetService(DatabaseService db, UndoService undo)
    {
        _db = db;
        _undo = undo;
        try
        {
            ProcessDueRecurring();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HomeBot Budget] Recurring processing skipped: {ex.Message}");
        }
    }

    /// <summary>
    /// Evaluates an amount expression and rounds it to cents (half away from zero), so every stored
    /// amount is a whole number of cents. Unparseable or non-finite input returns 0.
    /// </summary>
    public static double EvaluateAmount(string input) =>
        TryEvaluateAmount(input, out var amount) ? amount : 0;

    /// <summary>Like <see cref="EvaluateAmount"/> but tells a typo apart from a real zero.</summary>
    public static bool TryEvaluateAmount(string? input, out double amount)
    {
        amount = 0;
        if (string.IsNullOrWhiteSpace(input))
            return false;
        try
        {
            var value = Convert.ToDouble(new System.Data.DataTable().Compute(input.Trim(), ""));
            if (!double.IsFinite(value))
                return false;
            amount = BudgetMoney.Round(value);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Trimmed lower-case type; only the three types a person can enter by hand are accepted.</summary>
    internal static string NormalizeTransactionType(string? type)
    {
        var t = (type ?? "").Trim().ToLowerInvariant();
        if (t is "expense" or "income" or "reimbursement")
            return t;
        throw new ArgumentException("Type must be expense, income or reimbursement.");
    }

    private int GetPageSize(SqliteConnection conn, SqliteTransaction? tx = null)
    {
        var configCmd = conn.CreateCommand();
        configCmd.Transaction = tx;
        configCmd.CommandText = "SELECT Value FROM Settings WHERE Key = 'page_size'";
        var result = configCmd.ExecuteScalar();
        if (result != null && int.TryParse(result.ToString(), out int parsed) && parsed > 0)
            return parsed;
        return 10;
    }

    private static string NormalizeMonth(string? month)
    {
        if (!string.IsNullOrWhiteSpace(month) &&
            DateTime.TryParseExact(month.Trim(), "yyyy-MM", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _))
            return month.Trim();

        return DateTime.UtcNow.ToString("yyyy-MM");
    }

    private static bool MonthContainsDate(string month, string transactionDate)
    {
        if (transactionDate.Length >= 7 && transactionDate.StartsWith(month, StringComparison.Ordinal))
            return true;
        if (DateTime.TryParse(transactionDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            return dt.ToString("yyyy-MM") == month;
        return false;
    }

    private void Audit(ulong actor, string entityType, int entityId, string action, object? data = null)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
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

    private static double ToHomeAmount(double amount, double exchangeRate) =>
        exchangeRate <= 0 ? amount : amount * exchangeRate;

    // ——— Categories ———

    public List<BudgetCategoryModel> GetCategories()
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT Id, Name, Color, Icon, Visibility, IsTaxDeductible, SortOrder
            FROM BudgetCategories ORDER BY SortOrder, Name";
        using var reader = cmd.ExecuteReader();
        var list = new List<BudgetCategoryModel>();
        while (reader.Read())
            list.Add(ReadCategory(reader));
        return list;
    }

    public int CreateCategory(string name, string? color, string? icon, string visibility, bool isTaxDeductible, ulong actor)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO BudgetCategories (Name, Color, Icon, Visibility, IsTaxDeductible)
            VALUES ($n, $c, $i, $v, $tax)";
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$c", (object?)color ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$i", (object?)icon ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$v", visibility is "personal" ? "personal" : "household");
        cmd.Parameters.AddWithValue("$tax", isTaxDeductible ? 1 : 0);
        cmd.ExecuteNonQuery();
        var id = ReadLastId(conn);
        Audit(actor, "category", id, "create");
        return id;
    }

    public bool UpdateCategory(int id, string name, string? color, string? icon, string visibility, bool isTaxDeductible, ulong actor)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE BudgetCategories SET Name=$n, Color=$c, Icon=$i, Visibility=$v, IsTaxDeductible=$tax
            WHERE Id=$id";
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$c", (object?)color ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$i", (object?)icon ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$v", visibility is "personal" ? "personal" : "household");
        cmd.Parameters.AddWithValue("$tax", isTaxDeductible ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", id);
        var ok = cmd.ExecuteNonQuery() > 0;
        if (ok) Audit(actor, "category", id, "update");
        return ok;
    }

    public bool DeleteCategory(int id, ulong actor)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM BudgetCategories WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        var ok = cmd.ExecuteNonQuery() > 0;
        if (ok) Audit(actor, "category", id, "delete");
        return ok;
    }

    private static BudgetCategoryModel ReadCategory(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt32(0),
        Name = reader.GetString(1),
        Color = reader.IsDBNull(2) ? null : reader.GetString(2),
        Icon = reader.IsDBNull(3) ? null : reader.GetString(3),
        Visibility = reader.GetString(4),
        IsTaxDeductible = reader.GetInt64(5) != 0,
        SortOrder = reader.GetInt32(6)
    };

    private static int ReadLastId(SqliteConnection conn)
    {
        using var idCmd = conn.CreateCommand();
        idCmd.CommandText = "SELECT last_insert_rowid()";
        return Convert.ToInt32(idCmd.ExecuteScalar());
    }

    /// <summary>Empty or invalid colors become null so existing rows stay valid.</summary>
    private static string? NormalizeColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
            return null;
        var t = color.Trim();
        if (t.Length == 6 && t.All(Uri.IsHexDigit))
            t = "#" + t;
        if (t.Length is 4 or 7 && t[0] == '#')
            return t;
        return null;
    }

    private static object DbColor(string? color)
    {
        var n = NormalizeColor(color);
        return n is null ? DBNull.Value : n;
    }

    private static object DbCategoryId(int? categoryId) =>
        categoryId is null or <= 0 ? DBNull.Value : categoryId.Value;

    private static object DbAccountId(int? accountId) =>
        accountId is null or <= 0 ? DBNull.Value : accountId.Value;

    /// <summary>Income and reimbursements both add money to an account.</summary>
    internal static bool IsIncomeLikeType(string? type)
    {
        var t = (type ?? "").Trim().ToLowerInvariant();
        return t is "income" or "reimbursement";
    }

    /// <summary>Preferred default for income: a checking/savings account when one exists.</summary>
    private static int? FindDefaultDepositAccountId(SqliteConnection conn)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT Id FROM BudgetAccounts
            WHERE IsActive=1 AND lower(AccountType) IN ('checking','savings')
            ORDER BY Id LIMIT 1";
        var v = cmd.ExecuteScalar();
        if (v == null || v is DBNull)
        {
            cmd.CommandText = @"
                SELECT Id FROM BudgetAccounts
                WHERE lower(AccountType) IN ('checking','savings')
                ORDER BY Id LIMIT 1";
            v = cmd.ExecuteScalar();
        }

        return v == null || v is DBNull ? null : Convert.ToInt32(v);
    }
}
