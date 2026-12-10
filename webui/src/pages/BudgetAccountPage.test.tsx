import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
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

function shiftMonth(ym: string, delta: number): string {
  const [y, m] = ym.split("-").map(Number);
  const d = new Date(y, m - 1 + delta, 1);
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

  it("hides old-month rows when loading a new month fails", async () => {
    const base = createHomeBotFetchMock();
    const cur = currentMonth();
    vi.stubGlobal(
      "fetch",
      ((input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
        if (url.includes("/api/budget/accounts")) return Promise.resolve(jsonResponse([account]));
        if (url.includes("/api/budget/categories")) return Promise.resolve(jsonResponse([]));
        if (url.includes("/api/budget/transactions")) {
          if (!url.includes(`month=${cur}`)) {
            return Promise.resolve(new Response("nope", { status: 500 }));
          }
          return Promise.resolve(
            jsonResponse({
              items: [valuation(11, 250)],
              page: 0,
              pageSize: 25,
              totalCount: 1,
              hasNext: false,
              hasPrev: false,
            })
          );
        }
        return base(input, init);
      }) as typeof fetch
    );

    renderPage();
    expect(await screen.findByText(/\+\$250\.00 · updated/, {}, { timeout: 8000 })).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "‹" }));

    expect(await screen.findByText("Couldn't load this month's transactions.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Delete transaction" })).not.toBeInTheDocument();
  });

  it("keeps the loaded ledger page and can retry when Load more fails", async () => {
    const base = createHomeBotFetchMock();
    let pageOneCalls = 0;
    vi.stubGlobal(
      "fetch",
      ((input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
        if (url.includes("/api/budget/accounts")) return Promise.resolve(jsonResponse([account]));
        if (url.includes("/api/budget/categories")) return Promise.resolve(jsonResponse([]));
        if (url.includes("/api/budget/transactions")) {
          if (url.includes("page=1")) {
            pageOneCalls += 1;
            if (pageOneCalls === 1) {
              return Promise.resolve(new Response("page two exploded", { status: 500 }));
            }
            return Promise.resolve(
              jsonResponse({
                items: [valuation(12, 275)],
                page: 1,
                pageSize: 25,
                totalCount: 2,
                hasNext: false,
                hasPrev: true,
              })
            );
          }
          return Promise.resolve(
            jsonResponse({
              items: [valuation(11, 250)],
              page: 0,
              pageSize: 25,
              totalCount: 2,
              hasNext: true,
              hasPrev: false,
            })
          );
        }
        return base(input, init);
      }) as typeof fetch
    );

    renderPage();
    await screen.findByRole("heading", { name: "Brokerage" }, { timeout: 8000 });
    expect(screen.getAllByText("Value update")).toHaveLength(1);
    expect(screen.getAllByRole("button", { name: "Delete transaction" })).toHaveLength(1);

    fireEvent.click(screen.getByRole("button", { name: "Load more" }));

    expect(await screen.findByText(/page two exploded/)).toBeInTheDocument();
    // The first page's ledger rows are still rendered (not replaced by the empty-month state).
    expect(screen.getAllByText("Value update")).toHaveLength(1);
    expect(screen.getAllByRole("button", { name: "Delete transaction" })).toHaveLength(1);
    expect(screen.queryByText("Couldn't load this month's transactions.")).not.toBeInTheDocument();

    const retry = screen.getByRole("button", { name: "Load more" }) as HTMLButtonElement;
    expect(retry.disabled).toBe(false);

    fireEvent.click(retry);
    await waitFor(() => expect(screen.getAllByText("Value update")).toHaveLength(2));
    expect(screen.getAllByRole("button", { name: "Delete transaction" })).toHaveLength(2);
    expect(screen.queryByRole("button", { name: "Load more" })).not.toBeInTheDocument();
  });

  it("does not repopulate rows from a stale earlier-month response that resolves last", async () => {
    const cur = currentMonth();
    const prev = shiftMonth(cur, -1);
    const pending = new Map<string, (r: Response) => void>();
    const base = createHomeBotFetchMock();
    vi.stubGlobal(
      "fetch",
      ((input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
        if (url.includes("/api/budget/accounts")) return Promise.resolve(jsonResponse([account]));
        if (url.includes("/api/budget/categories")) return Promise.resolve(jsonResponse([]));
        if (url.includes("/api/budget/transactions")) {
          const month = /[?&]month=([^&]+)/.exec(url)?.[1] ?? "";
          return new Promise<Response>((resolve) => {
            pending.set(month, resolve);
          });
        }
        return base(input, init);
      }) as typeof fetch
    );

    renderPage();
    await waitFor(() => expect(pending.has(cur)).toBe(true));

    fireEvent.click(screen.getByRole("button", { name: "‹" }));
    await waitFor(() => expect(pending.has(prev)).toBe(true));

    // The newer month resolves first…
    await act(async () => {
      pending.get(prev)!(
        jsonResponse({
          items: [{ ...valuation(31, 333), transactionDate: `${prev}-15` }],
          page: 0,
          pageSize: 25,
          totalCount: 1,
          hasNext: false,
          hasPrev: false,
        })
      );
    });
    expect(await screen.findByText(/\+\$333\.00 · updated/)).toBeInTheDocument();
    expect(screen.getAllByText("Value update")).toHaveLength(1);

    // …then the stale earlier request lands, and must be discarded.
    await act(async () => {
      pending.get(cur)!(
        jsonResponse({
          items: [{ ...valuation(21, 111), transactionDate: `${cur}-15` }],
          page: 0,
          pageSize: 25,
          totalCount: 1,
          hasNext: false,
          hasPrev: false,
        })
      );
    });

    await waitFor(() => expect(screen.queryByText(/\+\$111\.00/)).toBeNull());
    expect(screen.getAllByText("Value update")).toHaveLength(1);
    expect(screen.getByText(/\+\$333\.00 · updated/)).toBeInTheDocument();
  });

  it("does not append a page-1 response that lands after the month changed", async () => {
    const cur = currentMonth();
    const prev = shiftMonth(cur, -1);
    let resolvePageOne: ((r: Response) => void) | undefined;
    const base = createHomeBotFetchMock();
    vi.stubGlobal(
      "fetch",
      ((input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
        if (url.includes("/api/budget/accounts")) return Promise.resolve(jsonResponse([account]));
        if (url.includes("/api/budget/categories")) return Promise.resolve(jsonResponse([]));
        if (url.includes("/api/budget/transactions")) {
          const month = /[?&]month=([^&]+)/.exec(url)?.[1] ?? "";
          if (month === cur && url.includes("page=1")) {
            return new Promise<Response>((resolve) => {
              resolvePageOne = resolve;
            });
          }
          if (month === cur) {
            return Promise.resolve(
              jsonResponse({
                items: [valuation(11, 250)],
                page: 0,
                pageSize: 25,
                totalCount: 2,
                hasNext: true,
                hasPrev: false,
              })
            );
          }
          return Promise.resolve(
            jsonResponse({
              items: [{ ...valuation(41, 222), transactionDate: `${prev}-15` }],
              page: 0,
              pageSize: 25,
              totalCount: 1,
              hasNext: false,
              hasPrev: false,
            })
          );
        }
        return base(input, init);
      }) as typeof fetch
    );

    renderPage();
    await screen.findByRole("heading", { name: "Brokerage" }, { timeout: 8000 });
    expect(screen.getAllByText("Value update")).toHaveLength(1);

    fireEvent.click(screen.getByRole("button", { name: "Load more" }));
    await waitFor(() => expect(resolvePageOne).toBeDefined());

    // Navigate to the previous month while page 1 is still in flight.
    fireEvent.click(screen.getByRole("button", { name: "‹" }));
    expect(await screen.findByText(/\+\$222\.00 · updated/)).toBeInTheDocument();
    expect(screen.getAllByText("Value update")).toHaveLength(1);

    await act(async () => {
      resolvePageOne!(
        jsonResponse({
          items: [valuation(12, 333)],
          page: 1,
          pageSize: 25,
          totalCount: 2,
          hasNext: false,
          hasPrev: true,
        })
      );
    });

    await waitFor(() => expect(screen.queryByText(/\+\$333\.00/)).toBeNull());
    // The newer month's single row is untouched; no page-1 rows were appended.
    expect(screen.getAllByText("Value update")).toHaveLength(1);
    expect(screen.getByText(/\+\$222\.00 · updated/)).toBeInTheDocument();
  });
});
