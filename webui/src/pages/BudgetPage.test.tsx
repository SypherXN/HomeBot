import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import App from "../App";
import type { BudgetTransactionListItem } from "../api";
import { AuthProvider } from "../auth/AuthContext";
import { CalendarZoneProvider } from "../calendar/CalendarZoneContext";
import { GuildRosterProvider } from "../hooks/GuildRosterContext";
import { ThemeProvider } from "../theme/ThemeProvider";
import { NavVisibilityProvider } from "../nav/NavVisibilityContext";
import { ToastProvider } from "../components/ToastProvider";
import { AUTH_STORAGE_ACTOR, AUTH_STORAGE_TOKEN } from "../auth/storageKeys";
import { createHomeBotFetchMock, getCalls, jsonResponse } from "../test/fetchMock";

function renderBudget(path = "/budget") {
  return render(
    <MemoryRouter initialEntries={[path]}>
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

const called = (mock: typeof fetch, fragment: string) =>
  getCalls(mock).some((c) => c.url.includes(fragment));

let nextId = 1;
function expense(merchant: string, amount: number): BudgetTransactionListItem {
  return {
    id: nextId++,
    type: "expense",
    amount,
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
    merchant,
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

function pageResponse(items: BudgetTransactionListItem[], hasNext: boolean, page = 0) {
  return jsonResponse({
    items,
    page,
    pageSize: 25,
    totalCount: items.length,
    hasNext,
    hasPrev: page > 0,
  });
}

function urlOf(input: RequestInfo | URL): string {
  return typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
}

/** Delegate everything to the shared mock except endpoint calls the test intercepts. */
function stubFetch(handler: (url: string) => Response | Promise<Response> | null) {
  const base = createHomeBotFetchMock();
  vi.stubGlobal(
    "fetch",
    ((input: RequestInfo | URL, init?: RequestInit) => {
      const custom = handler(urlOf(input));
      return Promise.resolve(custom ?? base(input, init));
    }) as typeof fetch
  );
  return base;
}

function currentMonth(): string {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}`;
}

function nextMonthOf(ym: string): string {
  const [y, m] = ym.split("-").map(Number);
  const d = new Date(y, m, 1);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}`;
}

class MockIntersectionObserver {
  static instances: MockIntersectionObserver[] = [];
  private readonly cb: IntersectionObserverCallback;

  constructor(cb: IntersectionObserverCallback) {
    this.cb = cb;
    MockIntersectionObserver.instances.push(this);
  }

  observe() {}
  unobserve() {}
  disconnect() {}
  takeRecords(): IntersectionObserverEntry[] {
    return [];
  }
  trigger(isIntersecting: boolean) {
    this.cb([{ isIntersecting } as IntersectionObserverEntry], this as unknown as IntersectionObserver);
  }
}

describe("BudgetPage — section-scoped loading", () => {
  let mock: ReturnType<typeof createHomeBotFetchMock>;

  beforeEach(() => {
    vi.stubEnv("VITE_API_BASE_URL", "http://localhost:5050");
    localStorage.setItem(AUTH_STORAGE_TOKEN, "budget-test-token");
    localStorage.setItem(AUTH_STORAGE_ACTOR, "300001");
    localStorage.removeItem("homebot-budget-mode");
    MockIntersectionObserver.instances = [];
    vi.stubGlobal("IntersectionObserver", MockIntersectionObserver);
    mock = createHomeBotFetchMock();
    vi.stubGlobal("fetch", mock);
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.unstubAllEnvs();
  });

  it("does not call plan-only section APIs until those sections open", async () => {
    renderBudget();
    await waitFor(() => expect(called(mock, "/api/budget/shares")).toBe(true), { timeout: 8000 });
    expect(called(mock, "/api/budget/audit")).toBe(false);
    expect(called(mock, "/api/budget/tax-summary")).toBe(false);
    expect(called(mock, "/api/budget/exchange-rates")).toBe(false);
    expect(called(mock, "/api/budget/tags")).toBe(false);

    fireEvent.click(screen.getByRole("button", { name: "Ledger" }));
    await waitFor(() => expect(called(mock, "/api/budget/tags")).toBe(true), { timeout: 8000 });
    expect(called(mock, "/api/budget/audit")).toBe(false);

    fireEvent.click(screen.getByRole("button", { name: "Plan" }));
    fireEvent.click(screen.getByRole("button", { name: "Tools" }));
    await waitFor(() => expect(called(mock, "/api/budget/audit")).toBe(true), { timeout: 8000 });
    expect(called(mock, "/api/budget/exchange-rates")).toBe(true);
    expect(called(mock, "/api/budget/tax-summary")).toBe(false);

    fireEvent.click(screen.getByRole("button", { name: "Year" }));
    await waitFor(() => expect(called(mock, "/api/budget/tax-summary")).toBe(true), { timeout: 8000 });
  });
});

describe("BudgetPage — chart views", () => {
  beforeEach(() => {
    vi.stubEnv("VITE_API_BASE_URL", "http://localhost:5050");
    localStorage.setItem(AUTH_STORAGE_TOKEN, "budget-test-token");
    localStorage.setItem(AUTH_STORAGE_ACTOR, "300001");
    localStorage.removeItem("homebot-budget-mode");
    MockIntersectionObserver.instances = [];
    vi.stubGlobal("IntersectionObserver", MockIntersectionObserver);
    vi.stubGlobal(
      "matchMedia",
      vi.fn(() => ({
        matches: false,
        media: "(pointer: coarse)",
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      }))
    );
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.unstubAllEnvs();
  });

  it("switches the pie between spend and income and shows the investment trend", async () => {
    stubFetch((url) => {
      const u = new URL(url);
      if (url.includes("/api/budget/summary/month")) {
        return jsonResponse({
          month: currentMonth(),
          totalIncome: 1000,
          totalExpenses: 200,
          net: 800,
          investedThisMonth: 0,
          investmentBalance: 0,
        });
      }
      if (url.includes("/api/budget/summary/by-category")) {
        return jsonResponse(
          u.searchParams.get("kind") === "income"
            ? [{ key: "1", label: "Salary", total: 1000, percent: 100 }]
            : [{ key: "2", label: "Groceries", total: 200, percent: 100 }]
        );
      }
      if (url.includes("/api/budget/summary/by-user")) {
        return jsonResponse(
          u.searchParams.get("kind") === "income"
            ? [{ key: "300001", label: "Matt", total: 1000, percent: 100 }]
            : [{ key: "300001", label: "Matt", total: 200, percent: 100 }]
        );
      }
      if (url.includes("/api/budget/investments/trend")) return jsonResponse([]);
      return null;
    });

    renderBudget();
    const heading = await screen.findByRole("heading", { name: "Charts" }, { timeout: 8000 });
    const charts = within(heading.closest("section") as HTMLElement);
    expect(await charts.findByText("Groceries")).toBeInTheDocument();

    fireEvent.click(charts.getByRole("button", { name: "Income" }));
    expect(await charts.findByText("Salary")).toBeInTheDocument();
    expect(charts.queryByText("Groceries")).not.toBeInTheDocument();

    fireEvent.click(charts.getByRole("button", { name: "Investments" }));
    expect(await charts.findByText(/No investment accounts yet/)).toBeInTheDocument();
    expect(charts.queryByRole("button", { name: "By Spender" })).not.toBeInTheDocument();

    fireEvent.click(charts.getByRole("button", { name: "Spend" }));
    fireEvent.click(charts.getByRole("button", { name: "By Spender" }));
    expect(await charts.findByText("Matt")).toBeInTheDocument();
  });
});

describe("BudgetPage — month feed staleness", () => {
  beforeEach(() => {
    vi.stubEnv("VITE_API_BASE_URL", "http://localhost:5050");
    localStorage.setItem(AUTH_STORAGE_TOKEN, "budget-test-token");
    localStorage.setItem(AUTH_STORAGE_ACTOR, "300001");
    localStorage.removeItem("homebot-budget-mode");
    MockIntersectionObserver.instances = [];
    vi.stubGlobal("IntersectionObserver", MockIntersectionObserver);
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.unstubAllEnvs();
  });

  it("keeps the newer month's feed when the older response resolves later", async () => {
    const thisMonth = currentMonth();
    const nextMonth = nextMonthOf(thisMonth);
    let releaseOld: () => void = () => {};
    let oldStarted = false;
    const oldGate = new Promise<Response>((resolve) => {
      releaseOld = () => resolve(pageResponse([expense("OldMerchant", 900)], false));
    });
    stubFetch((url) => {
      if (!url.includes("/api/budget/transactions")) return null;
      const u = new URL(url);
      const month = u.searchParams.get("month");
      const page = Number(u.searchParams.get("page") ?? "0");
      if (month === thisMonth && page === 0) {
        oldStarted = true;
        return oldGate;
      }
      if (month === nextMonth && page === 0) return pageResponse([expense("NewMerchant", 50)], false);
      return pageResponse([], false, page);
    });

    renderBudget();
    await waitFor(() => expect(oldStarted).toBe(true), { timeout: 8000 });
    fireEvent.click(screen.getByRole("button", { name: "Next month" }));
    await waitFor(() => expect(screen.getByText("NewMerchant")).toBeInTheDocument(), { timeout: 8000 });

    await act(async () => {
      releaseOld();
    });
    expect(screen.queryByText("OldMerchant")).not.toBeInTheDocument();
    expect(screen.getByText("NewMerchant")).toBeInTheDocument();
  });

  it("surfaces a failed month feed instead of showing an empty month", async () => {
    stubFetch((url) => {
      if (!url.includes("/api/budget/transactions")) return null;
      return jsonResponse({ detail: "feed exploded" }, 500);
    });
    renderBudget();
    await waitFor(() => expect(screen.getByText(/feed exploded/)).toBeInTheDocument(), { timeout: 8000 });
  });
});

describe("BudgetPage — ledger pagination", () => {
  beforeEach(() => {
    vi.stubEnv("VITE_API_BASE_URL", "http://localhost:5050");
    localStorage.setItem(AUTH_STORAGE_TOKEN, "budget-test-token");
    localStorage.setItem(AUTH_STORAGE_ACTOR, "300001");
    localStorage.removeItem("homebot-budget-mode");
    MockIntersectionObserver.instances = [];
    vi.stubGlobal("IntersectionObserver", MockIntersectionObserver);
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.unstubAllEnvs();
  });

  it("appends the next page once even when the observer fires twice", async () => {
    let phase: "overview" | "ledger" = "overview";
    const pageOneRequests: string[] = [];
    stubFetch((url) => {
      if (!url.includes("/api/budget/transactions")) return null;
      const page = Number(new URL(url).searchParams.get("page") ?? "0");
      if (phase === "overview") return pageResponse([], false);
      if (page === 1) {
        pageOneRequests.push(url);
        return pageResponse([expense("BravoCo", 20)], false, 1);
      }
      return pageResponse([expense("AlphaCo", 10)], true);
    });

    renderBudget();
    await waitFor(() => expect(screen.getByRole("button", { name: "Ledger" })).toBeInTheDocument(), {
      timeout: 8000,
    });
    phase = "ledger";
    fireEvent.click(screen.getByRole("button", { name: "Ledger" }));
    await waitFor(() => expect(screen.getByText("AlphaCo")).toBeInTheDocument(), { timeout: 8000 });
    await waitFor(() => expect(MockIntersectionObserver.instances.length).toBeGreaterThan(0));

    await act(async () => {
      const obs = MockIntersectionObserver.instances.at(-1)!;
      obs.trigger(true);
      obs.trigger(true);
    });
    await waitFor(() => expect(screen.getByText("BravoCo")).toBeInTheDocument(), { timeout: 8000 });
    expect(pageOneRequests).toHaveLength(1);
  });

  it("drops a superseded append when a filter reload replaces the page", async () => {
    let phase: "overview" | "ledger" = "overview";
    let releaseAppend: (() => void) | null = null;
    stubFetch((url) => {
      if (!url.includes("/api/budget/transactions")) return null;
      const u = new URL(url);
      const page = Number(u.searchParams.get("page") ?? "0");
      if (phase === "overview") return pageResponse([], false);
      if (u.searchParams.get("merchant") === "Coffee") return pageResponse([expense("FilteredCo", 5)], false);
      if (page === 1) {
        return new Promise<Response>((resolve) => {
          releaseAppend = () => resolve(pageResponse([expense("StaleCo", 99)], false, 1));
        });
      }
      return pageResponse([expense("AlphaCo", 10)], true);
    });

    renderBudget();
    await waitFor(() => expect(screen.getByRole("button", { name: "Ledger" })).toBeInTheDocument(), {
      timeout: 8000,
    });
    phase = "ledger";
    fireEvent.click(screen.getByRole("button", { name: "Ledger" }));
    await waitFor(() => expect(screen.getByText("AlphaCo")).toBeInTheDocument(), { timeout: 8000 });
    await waitFor(() => expect(MockIntersectionObserver.instances.length).toBeGreaterThan(0));

    await act(async () => {
      MockIntersectionObserver.instances.at(-1)!.trigger(true);
    });
    await waitFor(() => expect(releaseAppend).not.toBeNull());
    const release = releaseAppend as () => void;

    const merchantInput = screen.getByText("Merchant contains").nextElementSibling as HTMLInputElement;
    fireEvent.change(merchantInput, { target: { value: "Coffee" } });
    fireEvent.click(screen.getByRole("button", { name: "Apply filters" }));
    await waitFor(() => expect(screen.getByText("FilteredCo")).toBeInTheDocument(), { timeout: 8000 });

    await act(async () => {
      release();
    });
    expect(screen.queryByText("StaleCo")).not.toBeInTheDocument();
    expect(screen.queryByText("AlphaCo")).not.toBeInTheDocument();
    expect(screen.getByText("FilteredCo")).toBeInTheDocument();
  });

  it("injects a highlighted row once and does not duplicate it on append", async () => {
    Element.prototype.scrollIntoView = () => {};
    const highlighted = expense("HighlightCo", 30);
    const appended = expense("AppendedCo", 1);
    let pageZeroCalls = 0;
    stubFetch((url) => {
      if (!url.includes("/api/budget/transactions")) return null;
      const page = Number(new URL(url).searchParams.get("page") ?? "0");
      if (page === 1) return pageResponse([highlighted, appended], false, 1);
      pageZeroCalls += 1;
      // Ledger page 0 supplies a normal row; the month feed then supplies the highlighted one.
      return pageZeroCalls === 1
        ? pageResponse([expense("AlphaCo", 10)], true)
        : pageResponse([highlighted], false);
    });

    renderBudget(`/budget?tab=ledger&highlight=${highlighted.id}`);
    await waitFor(() => expect(screen.getByText("HighlightCo")).toBeInTheDocument(), { timeout: 8000 });
    await waitFor(() => expect(pageZeroCalls).toBeGreaterThanOrEqual(2));
    await waitFor(() => expect(MockIntersectionObserver.instances.length).toBeGreaterThan(0));

    await act(async () => {
      MockIntersectionObserver.instances.at(-1)!.trigger(true);
    });
    await waitFor(() => expect(screen.getByText("AppendedCo")).toBeInTheDocument(), { timeout: 8000 });
    expect(screen.getAllByText("HighlightCo")).toHaveLength(1);
  });
});
