import type { BudgetAccount } from "../api";
import { sumMoney } from "./budgetMoney";

/** Tracked-only accounts: money in/out is a transfer, value is refreshed by hand. */
export const INVESTMENT_ACCOUNT_TYPE = "investment";

function normalizedType(a: Pick<BudgetAccount, "accountType"> | null | undefined): string {
  return (a?.accountType ?? "").trim().toLowerCase();
}

export function isInvestmentAccount(
  a: Pick<BudgetAccount, "accountType"> | null | undefined
): boolean {
  return normalizedType(a) === INVESTMENT_ACCOUNT_TYPE;
}

export function isCreditAccount(
  a: Pick<BudgetAccount, "accountType"> | null | undefined
): boolean {
  return normalizedType(a) === "credit";
}

const TYPE_LABELS: Record<string, string> = {
  checking: "Checking",
  savings: "Savings",
  credit: "Credit",
  cash: "Cash",
  investment: "Investment",
};

export function accountTypeLabel(type: string | null | undefined): string {
  const key = (type ?? "").trim().toLowerCase();
  if (!key) return "Account";
  return TYPE_LABELS[key] ?? key.charAt(0).toUpperCase() + key.slice(1);
}

/** Accounts usable as the source of spend/income; investments are transfer-only. */
export function spendableAccounts(accounts: BudgetAccount[]): BudgetAccount[] {
  return accounts.filter((a) => !isInvestmentAccount(a));
}

/**
 * Picker options that still include the row's current account, so editing a legacy row whose
 * account is now an investment (or an opening balance on one) shows the real selection.
 */
export function withCurrentAccount(
  options: BudgetAccount[],
  currentId: string,
  all: BudgetAccount[]
): BudgetAccount[] {
  if (!currentId || options.some((a) => String(a.id) === currentId)) return options;
  const current = all.find((a) => String(a.id) === currentId);
  return current ? [...options, current] : options;
}

export type AccountTotals = {
  /** Checking, savings and cash — money you can spend today. */
  cash: number;
  /** Combined value of investment accounts. */
  investments: number;
  /** What is owed on credit cards, as a positive number. */
  creditDebt: number;
  /** Cash + investments − credit debt. */
  netWorth: number;
};

/** Active-account totals split the way the overview strip shows them. */
export function accountTotals(accounts: BudgetAccount[]): AccountTotals {
  const active = accounts.filter((a) => a.isActive !== false);
  const cash = sumMoney(
    active
      .filter((a) => !isCreditAccount(a) && !isInvestmentAccount(a))
      .map((a) => a.currentBalance)
  );
  const investments = sumMoney(active.filter(isInvestmentAccount).map((a) => a.currentBalance));
  // A positive credit balance is a refund: it is not debt and must not reduce it.
  const creditDebt = sumMoney(
    active.filter(isCreditAccount).map((a) => Math.abs(Math.min(0, a.currentBalance)))
  );
  return { cash, investments, creditDebt, netWorth: sumMoney([cash, investments, -creditDebt]) };
}
