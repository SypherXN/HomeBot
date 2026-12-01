import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import DashboardPage from "./DashboardPage";
import { AuthProvider, useAuth } from "../auth/AuthContext";
import { GuildRosterProvider } from "../hooks/GuildRosterContext";
import { NavVisibilityProvider } from "../nav/NavVisibilityContext";
import { ToastProvider } from "../components/ToastProvider";
import { AUTH_STORAGE_ACTOR, AUTH_STORAGE_TOKEN } from "../auth/storageKeys";
import { createHomeBotFetchMock, jsonResponse } from "../test/fetchMock";

function TokenSwitch() {
  const { setToken } = useAuth();
  return (
    <button type="button" onClick={() => setToken("token-b")}>
      switch token
    </button>
  );
}

function renderDashboard() {
  return render(
    <MemoryRouter initialEntries={["/"]}>
      <AuthProvider>
        <GuildRosterProvider>
          <NavVisibilityProvider>
            <ToastProvider>
              <DashboardPage />
              <TokenSwitch />
            </ToastProvider>
          </NavVisibilityProvider>
        </GuildRosterProvider>
      </AuthProvider>
    </MemoryRouter>
  );
}

const rosterCall = "/api/discord/guild/members";
const pairCall = "/api/money/summary";

describe("DashboardPage request lanes", () => {
  beforeEach(() => {
    localStorage.setItem(AUTH_STORAGE_TOKEN, "token-a");
    localStorage.setItem(AUTH_STORAGE_ACTOR, "300001");
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    localStorage.clear();
  });

  it("adds one pair summary when the roster arrives late, without repeating the base load", async () => {
    const base = createHomeBotFetchMock();
    let releaseRoster!: () => void;
    const rosterGate = new Promise<void>((r) => {
      releaseRoster = r;
    });
    const calls: string[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        calls.push(url);
        if (url.includes(rosterCall)) {
          await rosterGate;
          return jsonResponse({
            available: true,
            reason: null,
            guildId: "1",
            members: [
              { userId: "11", username: "alice", displayName: "Alice" },
              { userId: "22", username: "bob", displayName: "Bob" },
            ],
          });
        }
        if (url.includes(pairCall)) {
          return jsonResponse({
            user1Id: "11",
            user2Id: "22",
            user1Name: "alice",
            user1MemberLabel: "",
            user2Name: "bob",
            user2MemberLabel: "",
            balance: 0,
          });
        }
        return base(input, init);
      })
    );
    const baseCalls = () =>
      calls.filter((u) => !u.includes(rosterCall) && !u.includes(pairCall));

    renderDashboard();

    // The roster is still hanging, yet the whole base bundle has loaded.
    expect(await screen.findByText("Open tasks")).toBeInTheDocument();
    expect(baseCalls()).toHaveLength(14);
    expect(calls.some((u) => u.includes(pairCall))).toBe(false);
    expect(screen.getByText(/loading the household balance/i)).toBeInTheDocument();

    const before = baseCalls().length;
    await act(async () => {
      releaseRoster();
    });

    expect(await screen.findByText(/alice and bob are even/i)).toBeInTheDocument();
    await waitFor(() => expect(calls.filter((u) => u.includes(pairCall))).toHaveLength(1));
    // Late roster must not trigger the base requests again.
    expect(baseCalls()).toHaveLength(before);
  });

  it("drops the previous token's dashboard while the new token loads", async () => {
    const base = createHomeBotFetchMock();
    let releaseB!: () => void;
    let gateB: Promise<void> | null = null;
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        const auth = (init?.headers as Record<string, string> | undefined)?.Authorization ?? "";
        if (url.includes("/api/buy/items")) {
          if (auth === "Bearer token-b") {
            gateB ??= new Promise<void>((r) => {
              releaseB = r;
            });
            await gateB;
            return jsonResponse({ items: [], totalCount: 0, page: 0, pageSize: 10 });
          }
          return jsonResponse({
            items: [
              { id: 1, name: "Stale A milk", quantity: "1", store: "", tags: [], notes: "" },
            ],
            totalCount: 1,
            page: 0,
            pageSize: 10,
          });
        }
        return base(input, init);
      })
    );

    renderDashboard();
    expect(await screen.findByText("Stale A milk")).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "switch token" }));

    // Token A's data must not survive the switch, even before token B answers.
    expect(screen.queryByText("Stale A milk")).not.toBeInTheDocument();
    expect(screen.getByText("Loading overview…")).toBeInTheDocument();

    await act(async () => {
      releaseB();
    });
    expect(await screen.findByText("Nothing on the list.")).toBeInTheDocument();
    expect(screen.queryByText("Stale A milk")).not.toBeInTheDocument();
  });

  it("ignores a previous token's base load that finishes after the new token's", async () => {
    const base = createHomeBotFetchMock();
    let releaseA!: () => void;
    const gateA = new Promise<void>((r) => {
      releaseA = r;
    });
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        const auth = (init?.headers as Record<string, string> | undefined)?.Authorization ?? "";
        if (url.includes("/api/buy/items")) {
          if (auth === "Bearer token-a") {
            await gateA;
            return jsonResponse({
              items: [
                { id: 1, name: "Stale A milk", quantity: "1", store: "", tags: [], notes: "" },
              ],
              totalCount: 1,
              page: 0,
              pageSize: 10,
            });
          }
          return jsonResponse({ items: [], totalCount: 0, page: 0, pageSize: 10 });
        }
        return base(input, init);
      })
    );

    renderDashboard();
    // Token A's base load is still holding on the buy list.
    expect(await screen.findByText("Loading overview…")).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "switch token" }));
    expect(await screen.findByText("Nothing on the list.")).toBeInTheDocument();

    // Token A answers last; its result must be dropped, not painted over token B.
    await act(async () => {
      releaseA();
    });

    expect(screen.queryByText("Stale A milk")).not.toBeInTheDocument();
    expect(screen.getByText("Nothing on the list.")).toBeInTheDocument();
    expect(screen.queryByText("Loading overview…")).not.toBeInTheDocument();
  });

  it("reloads the base bundle and the pair summary on explicit retry", async () => {
    const base = createHomeBotFetchMock();
    const calls: string[] = [];
    let failBuy = true;
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        calls.push(url);
        if (url.includes(rosterCall)) {
          return jsonResponse({
            available: true,
            reason: null,
            guildId: "1",
            members: [
              { userId: "11", username: "alice", displayName: "Alice" },
              { userId: "22", username: "bob", displayName: "Bob" },
            ],
          });
        }
        if (url.includes(pairCall)) {
          return jsonResponse({
            user1Id: "11",
            user2Id: "22",
            user1Name: "alice",
            user1MemberLabel: "",
            user2Name: "bob",
            user2MemberLabel: "",
            balance: 0,
          });
        }
        if (url.includes("/api/buy/items")) {
          if (failBuy) return jsonResponse({ error: "boom" }, 500);
          return jsonResponse({ items: [], totalCount: 0, page: 0, pageSize: 10 });
        }
        return base(input, init);
      })
    );
    const baseCalls = () =>
      calls.filter((u) => !u.includes(rosterCall) && !u.includes(pairCall));

    renderDashboard();

    // Roster lane is independent: it resolved once even though the base bundle failed.
    expect(await screen.findByText(/could not load dashboard/i)).toBeInTheDocument();
    await waitFor(() => expect(calls.filter((u) => u.includes(pairCall))).toHaveLength(1));
    const firstBase = baseCalls().length;

    failBuy = false;
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));

    expect(await screen.findByText("Open tasks")).toBeInTheDocument();
    expect(screen.queryByText(/could not load dashboard/i)).not.toBeInTheDocument();
    expect(baseCalls().length).toBe(firstBase * 2);
    await waitFor(() => expect(calls.filter((u) => u.includes(pairCall))).toHaveLength(2));
  });
});
