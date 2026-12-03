import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { BudgetTransactionListItem } from "../../api";
import BudgetLedgerRow from "./BudgetLedgerRow";

const emptyRoster = { data: null, loading: false, error: null };

function row(overrides: Partial<BudgetTransactionListItem> = {}): BudgetTransactionListItem {
  return {
    id: 1,
    type: "valuation",
    amount: 125,
    amountInput: "12500.00",
    categoryId: null,
    categoryName: null,
    spentByUserId: "42",
    spentByMemberLabel: "Matt",
    accountId: 7,
    transferToAccountId: null,
    transferToAmount: null,
    note: "Value update",
    receiptUrl: null,
    merchant: null,
    transactionDate: "2026-01-15",
    clearedAt: null,
    isPending: false,
    currency: "USD",
    exchangeRateToHome: 1,
    tags: [],
    splits: [],
    shareSummary: null,
    ...overrides,
  };
}

function renderRow(item: BudgetTransactionListItem, onDelete = vi.fn()) {
  render(
    <BudgetLedgerRow
      row={item}
      actor="42"
      roster={emptyRoster}
      accountName="Brokerage"
      onEdit={vi.fn()}
      onDelete={onDelete}
    />
  );
  return onDelete;
}

describe("BudgetLedgerRow valuation rows", () => {
  afterEach(() => cleanup());

  it("labels a valuation as a neutral value update with a signed change", () => {
    renderRow(row());
    expect(screen.getByText("Value update")).toBeInTheDocument();
    expect(screen.getByText("+$125.00")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Edit transaction" })).not.toBeInTheDocument();
  });

  it("shows a loss with a minus sign and allows delete", () => {
    const onDelete = renderRow(row({ amount: -40 }));
    expect(screen.getByText("−$40.00")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Delete transaction" }));
    expect(onDelete).toHaveBeenCalledTimes(1);
  });

  it("does not offer bulk selection for valuation rows", () => {
    render(
      <BudgetLedgerRow
        row={row()}
        actor="42"
        roster={emptyRoster}
        accountName="Brokerage"
        selected={false}
        onToggleSelect={vi.fn()}
        onEdit={vi.fn()}
        onDelete={vi.fn()}
      />
    );
    expect(screen.queryByRole("checkbox")).not.toBeInTheDocument();
  });
});
