import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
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

function renderForm() {
  return render(
    <BudgetTransactionForm
      token="token"
      actor="u1"
      month="2026-10"
      categories={[]}
      accounts={[]}
      roster={roster}
      onSaved={async () => {}}
    />,
  );
}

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
