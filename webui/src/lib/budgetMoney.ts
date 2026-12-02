import type { CSSProperties } from "react";

/** Tabular-figure money text — keeps digits column-aligned like Monarch/Copilot tables. */
export const MONEY_TEXT = "font-mono tabular-nums tracking-tight";

/**
 * Whole cents (an integer), half away from zero. `toPrecision(15)` first strips binary noise so a
 * value typed as 1.005 (stored as 1.00499999999999989) counts as 1.01, matching the server.
 * Never returns -0.
 */
export function toCents(n: number): number {
  if (!Number.isFinite(n)) return 0;
  const cents = Math.round(Number((Math.abs(n) * 100).toPrecision(15)));
  if (cents === 0) return 0;
  return n < 0 ? -cents : cents;
}

/** Money rounded to cents, safe to compare, add and show. */
export function roundMoney(n: number): number {
  return toCents(n) / 100;
}

/** Sum of money values in integer cents, so 0.1 + 0.2 - 0.3 is exactly 0 and totals match their rows. */
export function sumMoney(values: Iterable<number>): number {
  let cents = 0;
  for (const v of values) cents += toCents(v);
  return cents / 100;
}

/**
 * Percent shares at `decimals` places that total exactly 100 (largest remainder, ties to the
 * earlier item). Non-positive totals get 0; all-zero input returns all zeros.
 */
export function allocatePercents(totals: number[], decimals = 1): number[] {
  const cents = totals.map((t) => Math.max(0, toCents(t)));
  const sum = cents.reduce((a, b) => a + b, 0);
  if (sum <= 0) return cents.map(() => 0);

  const scale = 10 ** decimals;
  const units = 100 * scale;
  const floors = cents.map((c) => Math.floor((c * units) / sum));
  // Integer remainder numerators share one denominator (sum), so they compare exactly.
  const remainders = cents.map((c) => (c * units) % sum);
  let left = units - floors.reduce((a, b) => a + b, 0);
  const order = [...cents.keys()]
    .filter((i) => cents[i] > 0)
    .sort((a, b) => remainders[b] - remainders[a] || a - b);
  for (let k = 0; left > 0 && order.length > 0; k++, left--) floors[order[k % order.length]] += 1;
  return floors.map((f) => f / scale);
}

export function formatMoney(n: number): string {
  return roundMoney(n).toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

/** Signed display money with +/− prefix. A value that rounds to zero shows as +$0.00, never −$0.00. */
export function formatSignedMoney(n: number): string {
  const r = roundMoney(n);
  return `${r < 0 ? "−" : "+"}$${formatMoney(Math.abs(r))}`;
}

/** Income and reimbursements both credit the chosen account (any active type). */
export function isIncomeLikeType(type: string | null | undefined): boolean {
  const t = (type ?? "").toLowerCase();
  return t === "income" || t === "reimbursement";
}

export function formatMonthLong(ym: string): string {
  const [y, m] = ym.split("-").map(Number);
  if (!y || !m) return ym;
  return new Date(y, m - 1, 1).toLocaleDateString(undefined, { month: "long", year: "numeric" });
}

export function ordinal(n: number): string {
  const s = ["th", "st", "nd", "rd"];
  const v = n % 100;
  return n + (s[(v - 20) % 10] ?? s[v] ?? s[0]);
}

/** Dot style for a category color string (hex or CSS color); empty → neutral slate dot. */
export function categoryDotStyle(color: string | null | undefined): CSSProperties {
  const c = color?.trim();
  return { backgroundColor: c || "#64748b" };
}
