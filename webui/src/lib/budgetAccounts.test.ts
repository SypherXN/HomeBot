import { describe, expect, it } from "vitest";
import type { BudgetAccount } from "../api";
import {
  accountTotals,
  accountTypeLabel,
  isInvestmentAccount,
  spendableAccounts,
  withCurrentAccount,
} from "./budgetAccounts";

function account(overrides: Partial<BudgetAccount>): BudgetAccount {
  return {
    id: 1,
    name: "Account",
    accountType: "checking",
    currency: "USD",
    creditLimit: null,
    currentBalance: 0,
    isActive: true,
    ...overrides,
  };
}

describe("accountTotals", () => {
  it("splits cash, investments and credit debt, and nets them", () => {
    const totals = accountTotals([
      account({ id: 1, accountType: "checking", currentBalance: 1200 }),
      account({ id: 2, accountType: "savings", currentBalance: 800 }),
      account({ id: 3, accountType: "cash", currentBalance: 50.25 }),
      account({ id: 4, accountType: "investment", currentBalance: 12500 }),
      account({ id: 5, accountType: "credit", currentBalance: -450.75, creditLimit: 2000 }),
    ]);

    expect(totals.cash).toBe(2050.25);
    expect(totals.investments).toBe(12500);
    expect(totals.creditDebt).toBe(450.75);
    expect(totals.netWorth).toBe(14099.5);
  });

  it("ignores archived accounts", () => {
    const totals = accountTotals([
      account({ id: 1, accountType: "checking", currentBalance: 100 }),
      account({ id: 2, accountType: "investment", currentBalance: 9999, isActive: false }),
    ]);
    expect(totals.cash).toBe(100);
    expect(totals.investments).toBe(0);
  });

  it("nets to a negative net worth when debt exceeds cash", () => {
    const totals = accountTotals([
      account({ id: 1, accountType: "checking", currentBalance: 100 }),
      account({ id: 2, accountType: "credit", currentBalance: -500, creditLimit: 1000 }),
    ]);
    expect(totals.cash).toBe(100);
    expect(totals.creditDebt).toBe(500);
    expect(totals.netWorth).toBe(-400);
  });

  it("normalizes credit types and keeps refunds out of debt", () => {
    const totals = accountTotals([
      account({ id: 1, accountType: " Credit ", currentBalance: -120 }),
      account({ id: 2, accountType: "credit", currentBalance: 25 }),
      account({ id: 3, accountType: "CREDIT", currentBalance: -30 }),
    ]);
    expect(totals.creditDebt).toBe(150);
    expect(totals.netWorth).toBe(-150);
  });
});

describe("investment account helpers", () => {
  it("recognises investment accounts case-insensitively", () => {
    expect(isInvestmentAccount({ accountType: "Investment" })).toBe(true);
    expect(isInvestmentAccount({ accountType: " savings " })).toBe(false);
    expect(isInvestmentAccount(null)).toBe(false);
  });

  it("keeps investments out of spend/income pickers", () => {
    const accounts = [
      account({ id: 1, accountType: "checking" }),
      account({ id: 2, accountType: "investment" }),
    ];
    expect(spendableAccounts(accounts).map((a) => a.id)).toEqual([1]);
  });

  it("labels account types for display", () => {
    expect(accountTypeLabel("investment")).toBe("Investment");
    expect(accountTypeLabel("checking")).toBe("Checking");
  });

  it("keeps the row's current account in a filtered picker", () => {
    const checking = account({ id: 1, accountType: "checking" });
    const brokerage = account({ id: 2, accountType: "investment" });
    expect(withCurrentAccount([checking], "2", [checking, brokerage])).toEqual([checking, brokerage]);
    expect(withCurrentAccount([checking], "1", [checking, brokerage])).toEqual([checking]);
    expect(withCurrentAccount([checking], "", [checking, brokerage])).toEqual([checking]);
  });
});
