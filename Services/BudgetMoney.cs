/// <summary>
/// Cent-level money helpers for budget totals and balances. Amounts are stored as REAL, so every
/// sum that is shown or compared goes through here: values round half away from zero to cents
/// and add in decimal, which removes binary float noise (0.1 + 0.2 - 0.3 is exactly 0.00).
/// </summary>
public static class BudgetMoney
{
    /// <summary>Beyond this a decimal cast is not meaningful; such values pass through unchanged.</summary>
    private const double MaxRoundable = 1e15;

    /// <summary>Round half away from zero to cents. Non-finite or absurd values pass through unchanged.</summary>
    public static double Round(double value) =>
        !double.IsFinite(value) || Math.Abs(value) > MaxRoundable ? value : (double)ToCents(value);

    /// <summary>
    /// Decimal view of <paramref name="value"/> rounded to cents (0 for non-finite or absurd input).
    /// The double to decimal cast keeps 15 significant digits, so 1.005 (stored as 1.00499999999999989)
    /// rounds to 1.01 as typed.
    /// </summary>
    public static decimal ToCents(double value)
    {
        if (!double.IsFinite(value) || Math.Abs(value) > MaxRoundable)
            return 0m;
        return Math.Round((decimal)value, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>Sum of cent-rounded values, added in decimal and returned as a double.</summary>
    public static double Sum(IEnumerable<double> values)
    {
        var total = 0m;
        foreach (var v in values)
            total += ToCents(v);
        return (double)total;
    }

    public static double Sum<T>(IEnumerable<T> items, Func<T, double> selector) =>
        Sum(items.Select(selector));

    /// <summary>
    /// Percent shares at <paramref name="decimals"/> places that total exactly 100 (largest remainder).
    /// Zero or negative totals get 0; when everything is zero the result is all zeros.
    /// Ties go to the earlier item, so the result is deterministic.
    /// </summary>
    public static double[] AllocatePercents(IReadOnlyList<double> totals, int decimals = 1)
    {
        var result = new double[totals.Count];
        var cents = totals.Select(t => Math.Max(0m, ToCents(t))).ToArray();
        var sum = cents.Sum();
        if (sum <= 0m)
            return result;

        var scale = (long)Math.Pow(10, decimals);
        var units = 100L * scale; // e.g. 1000 tenths of a percent
        var floors = new long[cents.Length];
        var remainders = new decimal[cents.Length];
        long allocated = 0;
        for (var i = 0; i < cents.Length; i++)
        {
            var exact = cents[i] / sum * units;
            floors[i] = (long)Math.Floor(exact);
            remainders[i] = exact - floors[i];
            allocated += floors[i];
        }

        var order = Enumerable.Range(0, cents.Length)
            .Where(i => cents[i] > 0m)
            .OrderByDescending(i => remainders[i])
            .ThenBy(i => i)
            .ToList();
        for (var k = 0; allocated < units && order.Count > 0; k++, allocated++)
            floors[order[k % order.Count]]++;

        for (var i = 0; i < floors.Length; i++)
            result[i] = (double)((decimal)floors[i] / scale);
        return result;
    }
}
