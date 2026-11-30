import type { BudgetTransactionListItem } from "../../api";
import type { BudgetMode } from "../../lib/budgetPrefs";

export type BudgetTab = "overview" | "ledger" | "splits" | "plan";
export type PlanSection = "plan" | "accounts" | "bills" | "goals" | "year" | "tools";

/**
 * Which month-scoped datasets the visible tab/section actually renders.
 * BudgetPage fetches only these, so hidden sections cost nothing.
 */
export type BudgetLoadPlan = {
  /** Month summary (stat strip / hero), overview only. */
  summary: boolean;
  /** Category/user summary slices for the charts and fairness card, full overview only. */
  charts: boolean;
  trends: boolean;
  tags: boolean;
  envelopes: boolean;
  goals: boolean;
  incomePlan: boolean;
  forecast: boolean;
  notifications: boolean;
  audit: boolean;
  tax: boolean;
  rates: boolean;
  bills: boolean;
  recurring: boolean;
  billSkips: boolean;
  /** Ledger page feed. */
  transactions: boolean;
  /** Whole-month feed behind insights/heatmap/attention. */
  monthFeed: boolean;
};

export function budgetLoadPlan(
  tab: BudgetTab,
  planSection: PlanSection,
  budgetMode: BudgetMode
): BudgetLoadPlan {
  const overview = tab === "overview";
  const fullOverview = overview && budgetMode === "full";
  const plan = tab === "plan";
  return {
    summary: overview,
    charts: fullOverview,
    trends: fullOverview,
    tags: tab === "ledger",
    envelopes: overview || (plan && (planSection === "plan" || planSection === "tools")),
    goals: fullOverview || (plan && planSection === "goals"),
    incomePlan: overview || (plan && planSection === "plan"),
    forecast: overview,
    notifications: overview,
    audit: plan && planSection === "tools",
    tax: plan && planSection === "year",
    rates: plan && planSection === "tools",
    bills: overview || (plan && planSection === "bills"),
    recurring: plan && planSection === "bills",
    billSkips: overview,
    transactions: tab === "ledger",
    monthFeed: overview,
  };
}

type FeedPage = { items: BudgetTransactionListItem[]; hasNext: boolean };

/** Safety valve against a server that never stops paginating; throws instead of truncating. */
const MAX_MONTH_FEED_PAGES = 500;

/**
 * Complete month feed: follows hasNext to the end. Any failed page rejects the
 * whole load, so callers never rank a partial month. Returns null as soon as
 * `isCurrent` reports a newer request, so a superseded feed stops paging at once
 * and cannot apply anything.
 */
export async function fetchAllMonthTransactions(
  fetchPage: (page: number) => Promise<FeedPage>,
  isCurrent: () => boolean = () => true
): Promise<BudgetTransactionListItem[] | null> {
  let all: BudgetTransactionListItem[] = [];
  for (let page = 0; ; page += 1) {
    if (!isCurrent()) return null;
    if (page >= MAX_MONTH_FEED_PAGES) {
      throw new Error(`Budget transaction feed did not finish after ${MAX_MONTH_FEED_PAGES} pages`);
    }
    const res = await fetchPage(page);
    if (!isCurrent()) return null;
    // Pages can overlap if rows shift between requests; a duplicated id must not double-rank.
    all = mergeTransactions(all, res.items);
    if (!res.hasNext) return all;
    if (res.items.length === 0) {
      throw new Error("Budget transaction feed reported more pages but returned none");
    }
  }
}

/** Append incoming rows, dropping ids already present (keeps first occurrence). */
export function mergeTransactions<T extends { id: number }>(base: T[], incoming: T[]): T[] {
  const seen = new Set(base.map((t) => t.id));
  const merged = [...base];
  for (const t of incoming) {
    if (seen.has(t.id)) continue;
    seen.add(t.id);
    merged.push(t);
  }
  return merged;
}

export type RequestGuard = {
  /** Start a request and return its sequence number. */
  begin(): number;
  /** True while the given request is the newest one started. */
  isCurrent(seq: number): boolean;
};

/** Latest-wins sequencing so an older response can never overwrite a newer one. */
export function createRequestGuard(): RequestGuard {
  let latest = 0;
  return {
    begin: () => {
      latest += 1;
      return latest;
    },
    isCurrent: (seq) => seq === latest,
  };
}
