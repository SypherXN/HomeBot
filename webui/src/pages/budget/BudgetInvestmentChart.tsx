import { type RefObject } from "react";
import {
  CartesianGrid,
  Line,
  LineChart,
  ResponsiveContainer,
  Tooltip,
  XAxis,
  YAxis,
} from "recharts";
import type { BudgetInvestmentTrendPoint } from "../../api";
import ChartTouchShell from "../../components/ChartTouchShell";
import { formatMoney, formatSignedMoney, sumMoney } from "../../lib/budgetMoney";
import { useTheme } from "../../theme/ThemeProvider";

type Props = {
  points: BudgetInvestmentTrendPoint[];
  chartRef?: RefObject<HTMLDivElement | null>;
};

function axisMoney(n: number): string {
  const sign = n < 0 ? "−" : "";
  const abs = Math.abs(n);
  if (abs >= 1_000_000) return `${sign}$${(abs / 1_000_000).toFixed(1)}M`;
  if (abs >= 1_000) return `${sign}$${(abs / 1_000).toFixed(abs >= 10_000 ? 0 : 1)}k`;
  return `${sign}$${Math.round(abs)}`;
}

function monthLabel(ym: string): string {
  const [y, m] = ym.split("-").map(Number);
  if (!y || !m) return ym;
  return new Date(y, m - 1, 1).toLocaleDateString(undefined, { month: "short" });
}

function money(n: number): string {
  return `${n < 0 ? "−" : ""}$${formatMoney(Math.abs(n))}`;
}

/** Investment value by month, with contributed/withdrawn/gain context for the window. */
export default function BudgetInvestmentChart({ points, chartRef }: Props) {
  const { theme } = useTheme();
  const dark = theme === "dark";
  const gridStroke = dark ? "#202741" : "#e2e8f0";
  const axisStroke = dark ? "#8a94bd" : "#64748b";
  const lineStroke = dark ? "#00f0ff" : "#0891b2";

  const contributed = sumMoney(points.map((p) => p.contributed));
  const withdrawn = sumMoney(points.map((p) => p.withdrawn));
  const gain = sumMoney(points.map((p) => p.gain));
  const current = points.length > 0 ? points[points.length - 1].value : 0;
  const period = points.length > 0 ? `${points.length} mo` : "";
  const series = points.map((p) => ({ ...p, label: monthLabel(p.month) }));

  return (
    <div className="space-y-3">
      <p className="text-xs text-slate-500">
        Last 12 months through this month — not tied to the month selected above. Value includes archived investment
        accounts; the Active investments stat on the overview counts only active ones.
      </p>
      <div className="grid grid-cols-2 gap-2 sm:grid-cols-4">
        <div className="hb-stat px-3 py-2">
          <p className="text-[11px] uppercase tracking-wide text-slate-500">Value (all)</p>
          <p className="mt-1 text-lg font-semibold text-white">{money(current)}</p>
        </div>
        <div className="hb-stat px-3 py-2">
          <p className="text-[11px] uppercase tracking-wide text-slate-500">Contributed ({period})</p>
          <p className="mt-1 text-lg font-semibold text-slate-200">${formatMoney(contributed)}</p>
        </div>
        <div className="hb-stat px-3 py-2">
          <p className="text-[11px] uppercase tracking-wide text-slate-500">Withdrawn ({period})</p>
          <p className="mt-1 text-lg font-semibold text-slate-200">${formatMoney(withdrawn)}</p>
        </div>
        <div className="hb-stat px-3 py-2">
          <p className="text-[11px] uppercase tracking-wide text-slate-500">Gain ({period})</p>
          <p
            className={`mt-1 text-lg font-semibold ${
              gain < 0 ? "text-rose-400" : gain > 0 ? "text-emerald-400" : "text-white"
            }`}
          >
            {formatSignedMoney(gain)}
          </p>
        </div>
      </div>

      <div ref={chartRef} className="h-56 w-full">
        <p className="mb-1 text-xs text-slate-500">Value at month end</p>
        <ChartTouchShell className="h-full w-full">
          {({ hideTooltip }) => (
            <ResponsiveContainer width="100%" height="100%">
              <LineChart data={series}>
                <CartesianGrid stroke={gridStroke} strokeDasharray="3 3" />
                <XAxis dataKey="label" stroke={axisStroke} tick={{ fontSize: 11 }} />
                <YAxis
                  stroke={axisStroke}
                  tick={{ fontSize: 11 }}
                  tickFormatter={(v) => axisMoney(Number(v ?? 0))}
                  width={52}
                />
                <Tooltip
                  active={hideTooltip ? false : undefined}
                  formatter={(v) => money(Number(v ?? 0))}
                  labelFormatter={(_label, payload) => {
                    const point = payload?.[0]?.payload as BudgetInvestmentTrendPoint | undefined;
                    if (!point) return "";
                    return `${point.month} · contributed $${formatMoney(point.contributed)} · gain ${formatSignedMoney(point.gain)}`;
                  }}
                />
                <Line
                  type="monotone"
                  dataKey="value"
                  name="Value"
                  stroke={lineStroke}
                  strokeWidth={2}
                  dot={{ r: 2 }}
                  activeDot={{ r: 4 }}
                />
              </LineChart>
            </ResponsiveContainer>
          )}
        </ChartTouchShell>
      </div>

      <p className="text-xs text-slate-500">
        Value includes transfers in and out plus gains and losses. Contributions are not spend.
      </p>
    </div>
  );
}
