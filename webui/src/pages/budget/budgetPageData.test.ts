import { describe, expect, it } from "vitest";
import type { BudgetTransactionListItem } from "../../api";
import {
  budgetLoadPlan,
  createRequestGuard,
  fetchAllMonthTransactions,
  mergeTransactions,
  type BudgetTab,
  type PlanSection,
} from "./budgetPageData";

function tx(id: number): BudgetTransactionListItem {
  return {
    id,
    type: "expense",
    amount: 10,
    amountInput: null,
    categoryId: null,
    categoryName: null,
    spentByUserId: "u1",
    spentByMemberLabel: "Matt",
    accountId: null,
    transferToAccountId: null,
    transferToAmount: null,
    note: null,
    receiptUrl: null,
    merchant: null,
    transactionDate: "2026-10-05",
    clearedAt: null,
    isPending: false,
    currency: "USD",
    exchangeRateToHome: 1,
    tags: [],
    splits: [],
    shareSummary: null,
  };
}

describe("fetchAllMonthTransactions", () => {
  it("follows hasNext past five pages and keeps every item in order", async () => {
    const pages = Array.from({ length: 8 }, (_, page) => ({
      items: [tx(page * 2 + 1), tx(page * 2 + 2)],
      hasNext: page < 7,
    }));
    const requested: number[] = [];
    const all = await fetchAllMonthTransactions(async (page) => {
      requested.push(page);
      return pages[page];
    });
    expect(requested).toEqual([0, 1, 2, 3, 4, 5, 6, 7]);
    expect(all.map((t) => t.id)).toEqual(pages.flatMap((p) => p.items.map((t) => t.id)));
  });

  it("rejects when any page fails instead of resolving a partial month", async () => {
    const requested: number[] = [];
    await expect(
      fetchAllMonthTransactions(async (page) => {
        requested.push(page);
        if (page === 2) throw new Error("page 2 failed");
        return { items: [tx(page)], hasNext: true };
      })
    ).rejects.toThrow("page 2 failed");
    expect(requested).toEqual([0, 1, 2]);
  });

  it("throws rather than spinning when a page claims more but returns nothing", async () => {
    await expect(
      fetchAllMonthTransactions(async (page) => ({ items: page === 0 ? [tx(1)] : [], hasNext: true }))
    ).rejects.toThrow(/returned none/);
  });

  it("dedupes overlapping pages so a shifted row is not counted twice", async () => {
    const all = await fetchAllMonthTransactions(async (page) =>
      page === 0
        ? { items: [tx(1), tx(2)], hasNext: true }
        : { items: [tx(2), tx(3)], hasNext: false }
    );
    expect(all?.map((t) => t.id)).toEqual([1, 2, 3]);
  });

  it("stops before requesting the next page once superseded", async () => {
    const requested: number[] = [];
    let current = true;
    const all = await fetchAllMonthTransactions(async (page) => {
      requested.push(page);
      current = false; // a newer month request wins while this page is in flight
      return { items: [tx(page + 1)], hasNext: true };
    }, () => current);
    expect(all).toBeNull();
    expect(requested).toEqual([0]);
  });
});

describe("mergeTransactions", () => {
  it("appends new ids in order and drops duplicates", () => {
    expect(mergeTransactions([tx(1), tx(2)], [tx(2), tx(3)]).map((t) => t.id)).toEqual([1, 2, 3]);
  });

  it("dedupes within a single page (replace path)", () => {
    expect(mergeTransactions([], [tx(1), tx(1), tx(2)]).map((t) => t.id)).toEqual([1, 2]);
  });

  it("keeps an injected highlight row first and does not re-add it from a page", () => {
    expect(mergeTransactions([tx(2)], [tx(1), tx(2)]).map((t) => t.id)).toEqual([2, 1]);
  });
});

describe("createRequestGuard", () => {
  it("lets a newer request win even when the older response resolves last", async () => {
    const guard = createRequestGuard();
    const applied: string[] = [];
    let releaseOld: () => void = () => {};
    const oldGate = new Promise<void>((resolve) => {
      releaseOld = resolve;
    });

    const request = async (label: string, wait: Promise<void>) => {
      const seq = guard.begin();
      await wait;
      if (guard.isCurrent(seq)) applied.push(label);
    };

    const older = request("2026-09", oldGate);
    const newer = request("2026-10", Promise.resolve());
    await newer;
    releaseOld();
    await older;
    expect(applied).toEqual(["2026-10"]);
  });
});

describe("budgetLoadPlan", () => {
  const flagsFor = (tab: BudgetTab, planSection: PlanSection = "plan", mode: "simple" | "full" = "full") =>
    budgetLoadPlan(tab, planSection, mode);

  it("loads only overview data on the overview tab", () => {
    expect(flagsFor("overview")).toMatchObject({
      summary: true,
      charts: true,
      trends: true,
      tags: false,
      forecast: true,
      notifications: true,
      bills: true,
      incomePlan: true,
      envelopes: true,
      goals: true,
      billSkips: true,
      audit: false,
      tax: false,
      rates: false,
      recurring: false,
      transactions: false,
      monthFeed: true,
    });
  });

  it("skips full-mode-only overview data in simple mode", () => {
    expect(flagsFor("overview", "plan", "simple")).toMatchObject({
      summary: true,
      charts: false,
      trends: false,
      goals: false,
    });
  });

  it("only fetches the ledger feed and tags on the ledger tab", () => {
    const flags = flagsFor("ledger");
    expect(flags).toMatchObject({ tags: true, transactions: true, monthFeed: false });
    expect(flags.summary).toBe(false);
    expect(flags.notifications).toBe(false);
    expect(flags.envelopes).toBe(false);
    expect(flags.audit).toBe(false);
  });

  it("fetches no month datasets for splits or plan sections that do not need them", () => {
    expect(Object.values(flagsFor("splits")).some(Boolean)).toBe(false);
    expect(Object.values(flagsFor("plan", "accounts")).some(Boolean)).toBe(false);
  });

  it("gates plan sections to their own endpoints", () => {
    expect(flagsFor("plan", "plan")).toMatchObject({ envelopes: true, incomePlan: true });
    expect(flagsFor("plan", "bills")).toMatchObject({ bills: true, recurring: true });
    expect(flagsFor("plan", "goals")).toMatchObject({ goals: true });
    expect(flagsFor("plan", "year")).toMatchObject({ tax: true });
    expect(flagsFor("plan", "tools")).toMatchObject({ audit: true, rates: true, envelopes: true });
    expect(flagsFor("plan", "tools").notifications).toBe(false);
    expect(flagsFor("plan", "year").audit).toBe(false);
    expect(flagsFor("plan", "bills").audit).toBe(false);
  });
});
