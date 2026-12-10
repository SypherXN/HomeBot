import { useCallback, useEffect, useRef, useState } from "react";
import {
  getBudgetGoals,
  getBudgetSummaryMonth,
  getBudgetTaxSummary,
  getBudgetTrends,
  type BudgetGoal,
  type BudgetTaxSummaryLine,
  type BudgetTrendPoint,
} from "../../api";
import { formatMoney, formatMonthLong, formatSignedMoney, sumMoney } from "../../lib/budgetMoney";
import { titleCase } from "../../lib/titleCase";

type Props = {
  token: string;
  year: number;
};

export default function BudgetAnnualSnapshot({ token, year }: Props) {
  const [taxLines, setTaxLines] = useState<BudgetTaxSummaryLine[]>([]);
  const [goals, setGoals] = useState<BudgetGoal[]>([]);
  const [trends, setTrends] = useState<BudgetTrendPoint[]>([]);
  const [ytdIncome, setYtdIncome] = useState(0);
  const [ytdExpenses, setYtdExpenses] = useState(0);
  const [summaryWarning, setSummaryWarning] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const loadSeqRef = useRef(0);

  const load = useCallback(async () => {
    const seq = ++loadSeqRef.current;
    setLoading(true);
    setError(null);
    setSummaryWarning(null);
    try {
      const now = new Date();
      const currentYear = now.getFullYear();
      const monthsBack = Math.min(
        36,
        year < currentYear ? Math.max(12, (currentYear - year) * 12 + (now.getMonth() + 1) + 1) : 12
      );
      const months = Array.from({ length: 12 }, (_, i) => `${year}-${String(i + 1).padStart(2, "0")}`);
      const [tax, g, tr, ...summaries] = await Promise.all([
        getBudgetTaxSummary(token, year),
        getBudgetGoals(token),
        getBudgetTrends(token, monthsBack, "category"),
        ...months.map((m) =>
          getBudgetSummaryMonth(token, m).then(
            (data) => ({ ok: true as const, month: m, data }),
            (err: unknown) => ({ ok: false as const, month: m, err })
          )
        ),
      ]);
      if (seq !== loadSeqRef.current) return;

      const failedMonths: string[] = [];
      let firstSummaryError: unknown = null;
      const incomes: number[] = [];
      const expensesList: number[] = [];
      for (const s of summaries) {
        if (!s.ok) {
          failedMonths.push(s.month);
          if (firstSummaryError === null) firstSummaryError = s.err;
          continue;
        }
        incomes.push(s.data.totalIncome);
        expensesList.push(s.data.totalExpenses);
      }
      if (failedMonths.length === months.length) {
        throw firstSummaryError instanceof Error
          ? firstSummaryError
          : new Error("Failed to load monthly summaries.");
      }

      setTaxLines(tax);
      setGoals(g);
      setTrends(tr);
      setYtdIncome(sumMoney(incomes));
      setYtdExpenses(sumMoney(expensesList));
      if (failedMonths.length > 0) {
        setSummaryWarning(
          `Some monthly summaries failed to load (${failedMonths.join(", ")}); YTD totals may be incomplete.`
        );
      }
    } catch (e) {
      if (seq !== loadSeqRef.current) return;
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      if (seq === loadSeqRef.current) {
        setLoading(false);
      }
    }
  }, [token, year]);

  useEffect(() => {
    void load();
  }, [load]);

  const taxTotal = sumMoney(taxLines.map((l) => l.total));

  const yearPrefix = `${year}-`;
  const trendByMonth = new Map<string, number>();
  for (const t of trends) {
    if (!t.month.startsWith(yearPrefix)) continue;
    trendByMonth.set(t.month, (trendByMonth.get(t.month) ?? 0) + t.total);
  }
  const trendMonths = [...trendByMonth.entries()].sort((a, b) => a[0].localeCompare(b[0]));

  const currentYear = new Date().getFullYear();
  const isCurrentYear = year === currentYear;
  const isFutureYear = year > currentYear;

  return (
    <section className="hb-card p-4">
      <h2 className="mb-1 text-lg font-medium text-white">Annual snapshot — {year}</h2>
      <p className="mb-4 text-xs text-slate-500">
        {isCurrentYear ? "Year-to-date" : "Year"} totals, tax-tagged spending, savings goals, and monthly spend trend.
      </p>

      {loading && <p className="text-sm text-slate-500">Loading…</p>}
      {error && <p className="text-sm text-red-300">{error}</p>}
      {!loading && !error && summaryWarning && (
        <p className="mb-3 rounded border border-amber-700/50 bg-amber-950/30 px-3 py-2 text-xs text-amber-200">
          {summaryWarning}
        </p>
      )}

      {!loading && !error && (
        <div className="space-y-4">
          <div className="grid gap-3 sm:grid-cols-3">
            <div className="rounded-lg border border-slate-800 bg-slate-950/50 p-3">
              <div className="text-xs text-slate-400">{isCurrentYear ? "YTD income" : "Year totals income"}</div>
              <div className="text-lg font-semibold text-emerald-400">${formatMoney(ytdIncome)}</div>
            </div>
            <div className="rounded-lg border border-slate-800 bg-slate-950/50 p-3">
              <div className="text-xs text-slate-400">{isCurrentYear ? "YTD expenses" : "Year totals expenses"}</div>
              <div className="text-lg font-semibold text-amber-300">${formatMoney(ytdExpenses)}</div>
            </div>
            <div className="rounded-lg border border-slate-800 bg-slate-950/50 p-3">
              <div className="text-xs text-slate-400">{isCurrentYear ? "YTD net" : "Year totals net"}</div>
              <div className="text-lg font-semibold text-white">{formatSignedMoney(ytdIncome - ytdExpenses)}</div>
            </div>
          </div>
          {isFutureYear && ytdIncome === 0 && ytdExpenses === 0 && (
            <p className="text-xs text-slate-500">{year} is in the future; no activity recorded yet.</p>
          )}

          <div className="grid gap-4 lg:grid-cols-2">
            <div>
              <h3 className="mb-2 text-sm font-medium text-slate-300">Tax-deductible ({year})</h3>
              {taxLines.length === 0 ? (
                <p className="text-sm text-slate-500">No tax-tagged categories with spending.</p>
              ) : (
                <>
                  <ul className="space-y-1 text-sm text-slate-300">
                    {taxLines.map((l) => (
                      <li key={l.categoryId} className="flex justify-between rounded border border-slate-800 px-2 py-1">
                        <span>{titleCase(l.categoryName)}</span>
                        <span>${formatMoney(l.total)}</span>
                      </li>
                    ))}
                  </ul>
                  <p className="mt-2 text-xs text-slate-400">Total: ${formatMoney(taxTotal)}</p>
                </>
              )}
            </div>
            <div>
              <h3 className="mb-2 text-sm font-medium text-slate-300">Savings goals</h3>
              {goals.length === 0 ? (
                <p className="text-sm text-slate-500">No goals defined.</p>
              ) : (
                <ul className="space-y-2 text-sm">
                  {goals.map((g) => (
                    <li key={g.id} className="rounded border border-slate-800 px-2 py-2 text-slate-300">
                      <div className="flex justify-between gap-2">
                        <span>{g.name}</span>
                        <span>
                          ${formatMoney(g.currentAmount)} / ${formatMoney(g.targetAmount)}
                        </span>
                      </div>
                      <div className="mt-1 h-1.5 overflow-hidden rounded-full bg-slate-800">
                        <div
                          className="h-full bg-gradient-to-r from-blue-600 to-blue-700"
                          style={{ width: `${Math.min(100, g.percentComplete)}%` }}
                        />
                      </div>
                    </li>
                  ))}
                </ul>
              )}
            </div>
          </div>

          <div>
            <h3 className="mb-2 text-sm font-medium text-slate-300">Monthly spending (all categories)</h3>
            {trendMonths.length > 0 ? (
              <ul className="flex flex-wrap gap-2 text-xs">
                {trendMonths.map(([m, total]) => (
                  <li key={m} className="rounded bg-slate-800 px-2 py-1 text-slate-300">
                    {formatMonthLong(m)}: ${formatMoney(total)}
                  </li>
                ))}
              </ul>
            ) : (
              <p className="text-sm text-slate-500">Monthly trend is only available for the last 36 months.</p>
            )}
          </div>
        </div>
      )}
    </section>
  );
}
