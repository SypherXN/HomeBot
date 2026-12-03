import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import type { BudgetAccount } from "../../api";
import type { DiscordGuildRosterState } from "../../hooks/useDiscordGuildRoster";
import { postBudgetTransaction } from "../../api";
import BudgetTransactionForm from "./BudgetTransactionForm";

vi.mock("../../api", async (importOriginal) => ({
  ...await importOriginal<typeof import("../../api")>(),
  postBudgetTransaction: vi.fn().mockResolvedValue({}),
}));
vi.mock("../../hooks/useMerchantSuggestions", () => ({
  useMerchantSuggestions: () => ({ merchants: [], suggestion: null }),
}));

const roster: DiscordGuildRosterState = {
  loading: false,
  error: null,
  data: { available: true, reason: null, guildId: "g", members: [] },
};

function renderForm(accounts: BudgetAccount[] = []) {
  return render(
    <BudgetTransactionForm
      token="token"
      actor="u1"
      month="2026-10"
      categories={[]}
      accounts={accounts}
      roster={roster}
      onSaved={async () => {}}
    />,
  );
}

const accounts: BudgetAccount[] = [
  {
    id: 1,
    name: "Checking",
    accountType: "checking",
    currency: "USD",
    creditLimit: null,
    currentBalance: 500,
    isActive: true,
  },
  {
    id: 2,
    name: "Brokerage",
    accountType: "investment",
    currency: "USD",
    creditLimit: null,
    currentBalance: 12500,
    isActive: true,
  },
];

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

it("starts collapsed and reveals all four optional fields", () => {
  renderForm();
  const button = screen.getByRole("button", { name: "More options" });
  expect(button).toHaveAttribute("aria-expanded", "false");
  expect(screen.getByPlaceholderText("Note")).not.toBeVisible();
  expect(screen.getByPlaceholderText("Receipt URL (optional)")).not.toBeVisible();
  fireEvent.click(button);
  expect(button).toHaveAttribute("aria-expanded", "true");
  expect(screen.getByPlaceholderText("Receipt URL (optional)")).toBeVisible();
  expect(screen.getByPlaceholderText("Tags (comma-separated)")).toBeVisible();
  expect(screen.getByLabelText("Currency (3-letter)")).toBeVisible();
  expect(screen.getByPlaceholderText("Note")).toBeVisible();
});

it("summarizes populated fields when collapsed and submits their values", async () => {
  renderForm();
  fireEvent.change(screen.getByPlaceholderText("Amount"), { target: { value: "12.50" } });
  fireEvent.click(screen.getByRole("button", { name: "More options" }));
  fireEvent.change(screen.getByPlaceholderText("Receipt URL (optional)"), { target: { value: "https://example.com/receipt" } });
  fireEvent.change(screen.getByPlaceholderText("Tags (comma-separated)"), { target: { value: "food, lunch" } });
  fireEvent.change(screen.getByLabelText("Currency (3-letter)"), { target: { value: "eur" } });
  fireEvent.change(screen.getByPlaceholderText("Note"), { target: { value: "Lunch" } });
  fireEvent.click(screen.getByRole("button", { name: "More options" }));
  expect(screen.getByRole("button", { name: /More options.*Set: Receipt URL, Tags, Currency, Note/ })).toHaveAttribute("aria-expanded", "false");
  fireEvent.click(screen.getByRole("button", { name: "Save" }));
  await waitFor(() => expect(postBudgetTransaction).toHaveBeenCalledWith(
    "token", "u1", expect.objectContaining({
      amountInput: "12.50",
      receiptUrl: "https://example.com/receipt",
      tags: ["food", "lunch"],
      currency: "EUR",
      note: "Lunch",
    }), expect.any(String),
  ));
});

it("clears an investment transfer source when switching to an expense", async () => {
  renderForm(accounts);
  fireEvent.click(screen.getByRole("button", { name: "Transfer" }));
  fireEvent.click(screen.getByRole("button", { name: "From" }));
  fireEvent.click(screen.getByRole("option", { name: /Brokerage/ }));
  expect(screen.getByText(/Brokerage/)).toBeInTheDocument();

  fireEvent.click(screen.getByRole("button", { name: "Expense" }));
  expect(screen.queryByText(/Brokerage/)).not.toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Account (default)" })).toBeInTheDocument();

  fireEvent.change(screen.getByPlaceholderText("Amount"), { target: { value: "20" } });
  fireEvent.click(screen.getByRole("button", { name: "Save" }));
  await waitFor(() => expect(postBudgetTransaction).toHaveBeenCalled());
  const body = vi.mocked(postBudgetTransaction).mock.calls[0][2];
  expect(body.type).toBe("expense");
  expect(body.accountId).toBeUndefined();
});
