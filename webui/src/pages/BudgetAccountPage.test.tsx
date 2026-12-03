import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import App from "../App";
import type { BudgetAccount, BudgetTransactionListItem } from "../api";
import { AuthProvider } from "../auth/AuthContext";
import { CalendarZoneProvider } from "../calendar/CalendarZoneContext";
import { GuildRosterProvider } from "../hooks/GuildRosterContext";
import { ThemeProvider } from "../theme/ThemeProvider";
import { NavVisibilityProvider } from "../nav/NavVisibilityContext";
import { ToastProvider } from "../components/ToastProvider";
import { AUTH_STORAGE_ACTOR, AUTH_STORAGE_TOKEN } from "../auth/storageKeys";
import { createHomeBotFetchMock, getCalls, jsonResponse } from "../test/fetchMock";

function currentMonth(): string {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}`;
}

const account: BudgetAccount = {
  id: 7,
  name: "Brokerage",
  accountType: "investment",
  currency: "USD",
  creditLimit: null,
  currentBalance: 12500,
  isActive: true,
  openingBalanceTransactionId: 1,
  openingBalanceAmount: 12000,
};

function valuation(id: number, amount: number): BudgetTransactionListItem {
  return {
    id,
    type: "valuation",
    amount,
    amountInput: null,
    categoryId: null,
    categoryName: null,
    spentByUserId: "300001",
    spentByMemberLabel: "Matt",
    accountId: 7,
    transferToAccountId: null,
    transferToAmount: null,
    note: "Value update",
    receiptUrl: null,
    merchant: null,
    transactionDate: `${currentMonth()}-15`,
    clearedAt: null,
    isPending: false,
    currency: "USD",
    exchangeRateToHome: 1,
    tags: [],
    splits: [],
    shareSummary: null,
  };
}

function renderPage() {
  return render(
    <MemoryRouter initialEntries={["/budget/accounts/7"]}>
      <AuthProvider>
        <GuildRosterProvider>
          <ThemeProvider>
            <NavVisibilityProvider>
              <CalendarZoneProvider>
                <ToastProvider>
                  <App />
                </ToastProvider>
              </CalendarZoneProvider>
            </NavVisibilityProvider>
          </ThemeProvider>
        </GuildRosterProvider>
      </AuthProvider>
    </MemoryRouter>
  );
}

function stubPageFetch(rows: BudgetTransactionListItem[]) {
  const base = createHomeBotFetchMock();
  vi.stubGlobal(
    "fetch",
    ((input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
      const method = (init?.method ?? "GET").toUpperCase();
      if (method === "DELETE") return base(input, init);
      if (url.includes("/api/budget/accounts")) return Promise.resolve(jsonResponse([account]));
      if (url.includes("/api/budget/categories")) return Promise.resolve(jsonResponse([]));
      if (url.includes("/api/budget/transactions")) {
        return Promise.resolve(
          jsonResponse({
            items: rows,
            page: 0,
            pageSize: 25,
            totalCount: rows.length,
            hasNext: false,
            hasPrev: false,
          })
        );
      }
      return base(input, init);
    }) as typeof fetch
  );
  return base;
}

describe("BudgetAccountPage — investment valuations", () => {
  beforeEach(() => {
    vi.stubEnv("VITE_API_BASE_URL", "http://localhost:5050");
    localStorage.setItem(AUTH_STORAGE_TOKEN, "budget-test-token");
    localStorage.setItem(AUTH_STORAGE_ACTOR, "300001");
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.unstubAllEnvs();
  });

  it("shows the newest valuation when two share a date", async () => {
    stubPageFetch([valuation(11, 250), valuation(10, 100)]);
    renderPage();
    await screen.findByRole("heading", { name: "Brokerage" }, { timeout: 8000 });
    expect(await screen.findByText(/\+\$250\.00 · updated/)).toBeInTheDocument();
  });

  it("deletes a mistaken value update from this page", async () => {
    const base = stubPageFetch([valuation(11, 250), valuation(10, 100)]);
    renderPage();
    await screen.findByRole("heading", { name: "Brokerage" }, { timeout: 8000 });

    fireEvent.click(screen.getAllByRole("button", { name: "Delete transaction" })[0]);
    const dialog = await screen.findByRole("dialog");
    fireEvent.click(within(dialog).getByRole("button", { name: "Delete" }));

    await waitFor(() =>
      expect(
        getCalls(base).some(
          (c) => c.method === "DELETE" && c.url.includes("/api/budget/transactions/11")
        )
      ).toBe(true)
    );
  });
});
