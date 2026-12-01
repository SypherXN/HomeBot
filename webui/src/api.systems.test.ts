import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  AUTH_STORAGE_EPOCH,
  apiJson,
  deleteBuyItem,
  getAuthMe,
  getBudgetAccounts,
  getBudgetCategories,
  getBudgetNotifications,
  getBudgetNotificationCount,
  getBuy,
  getBuyStoreCatalog,
  getCalendarRange,
  getHealth,
  getMeta,
  getMoneySummary,
  getMoneyTransactions,
  getWishlist,
  patchBudgetTransaction,
  postAuthLogin,
  postBudgetTransaction,
  putBudgetAccountOrder,
  postBuyItem,
  postCalendarItem,
  postMoneyExpenseSplit,
  postMoneyPayment,
  postUndo,
  postWishlistItem,
  putBuyStoreCatalog,
  rotateAuthEpoch,
} from "./api";
import { AUTH_ACCESS_REFRESHED_EVENT, AUTH_STORAGE_REFRESH, AUTH_STORAGE_TOKEN } from "./auth/storageKeys";
import { createHomeBotFetchMock, getCalls, jsonResponse } from "./test/fetchMock";

const TOKEN = "test-bearer";
const ACTOR = "300001";

const REFRESH_BODY = {
  accessToken: "fresh-access",
  refreshToken: "fresh-refresh",
  tokenType: "Bearer",
  expiresInSeconds: 900,
  username: "u",
  discordUserId: "1",
  refreshExpiresInSeconds: 86400,
};

type RefreshTestCall = {
  url: string;
  method: string;
  headers: Record<string, string>;
  body?: string;
  signal?: AbortSignal | null;
};

const isRefresh = (c: RefreshTestCall) => c.url.includes("/api/auth/refresh");
const isBuyItems = (c: RefreshTestCall) => c.url.includes("/api/buy/items");
const tick = () => new Promise<void>((resolve) => setTimeout(resolve, 0));

const EPOCH = "epoch-1";

/** The shared storage a tab reads at request time: one live session under an epoch. */
function setSession(access: string, refresh: string, epoch = EPOCH) {
  localStorage.setItem(AUTH_STORAGE_TOKEN, access);
  localStorage.setItem(AUTH_STORAGE_REFRESH, refresh);
  localStorage.setItem(AUTH_STORAGE_EPOCH, epoch);
}

/**
 * jsdom 29 has no BroadcastChannel, so fake one and fan messages out to the other
 * "tabs" (instances). Hoisted so the api module binds its listener at import time.
 */
const crossTab = vi.hoisted(() => {
  class FakeBroadcastChannel {
    static instances: FakeBroadcastChannel[] = [];
    readonly name: string;
    onmessage: ((ev: MessageEvent) => void) | null = null;
    readonly posted: unknown[] = [];
    constructor(name: string) {
      this.name = name;
      FakeBroadcastChannel.instances.push(this);
    }
    postMessage(data: unknown) {
      this.posted.push(data);
      for (const other of FakeBroadcastChannel.instances) {
        if (other !== this) other.onmessage?.({ data } as MessageEvent);
      }
    }
    close() {}
  }
  (globalThis as unknown as { BroadcastChannel?: unknown }).BroadcastChannel = FakeBroadcastChannel;
  return { FakeBroadcastChannel };
});

/** Fetch stub recording calls; the caller decides each response. */
function installRefreshFetch(handle: (call: RefreshTestCall) => Response | Promise<Response>) {
  const calls: RefreshTestCall[] = [];
  const mock = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
    const headers: Record<string, string> = {};
    if (init?.headers instanceof Headers) {
      init.headers.forEach((v, k) => {
        headers[k] = v;
      });
    } else if (init?.headers && typeof init.headers === "object") {
      Object.assign(headers, init.headers as Record<string, string>);
    }
    const call: RefreshTestCall = {
      url,
      method: (init?.method ?? "GET").toUpperCase(),
      headers,
      body: typeof init?.body === "string" ? init.body : undefined,
      signal: init?.signal,
    };
    calls.push(call);
    return handle(call);
  }) as typeof fetch;
  vi.stubGlobal("fetch", mock);
  return { calls, mock };
}

describe("API client — all subsystems", () => {
  let fetchMock: ReturnType<typeof createHomeBotFetchMock>;

  beforeEach(() => {
    vi.stubEnv("VITE_API_BASE_URL", "http://localhost:5050");
    fetchMock = createHomeBotFetchMock();
    vi.stubGlobal("fetch", fetchMock);
    for (const channel of crossTab.FakeBroadcastChannel.instances) channel.posted.length = 0;
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    vi.unstubAllEnvs();
  });

  function lastCall() {
    const calls = getCalls(fetchMock);
    return calls[calls.length - 1]!;
  }

  /** The channel the api module opened at import time (first instance created). */
  function moduleChannel() {
    return crossTab.FakeBroadcastChannel.instances[0]!;
  }

  /** Drive one successful rotation in this tab: 401, refresh, retry. */
  async function rotateHere() {
    setSession("stale", "stale-refresh");
    installRefreshFetch((call) => {
      if (isRefresh(call)) return jsonResponse(REFRESH_BODY);
      if (isBuyItems(call)) {
        return call.headers.Authorization === "Bearer stale"
          ? new Response("expired", { status: 401, statusText: "Unauthorized" })
          : jsonResponse({ ok: true });
      }
      return jsonResponse({});
    });
    await apiJson("/api/buy/items", { token: "stale" });
  }

  it("reads public health and meta without auth header", async () => {
    await getHealth();
    await getMeta();
    const healthCall = getCalls(fetchMock)[0]!;
    expect(healthCall.url).toContain("/api/health");
    expect(healthCall.headers.Authorization).toBeUndefined();
    expect(lastCall().url).toContain("/api/meta");
  });

  it("buy: POST includes actorUserId and snowflake-safe assignedTo", async () => {
    await postBuyItem(TOKEN, ACTOR, {
      name: "Milk",
      assignedTo: "9007199254740991",
    });
    const call = lastCall();
    expect(call.method).toBe("POST");
    expect(call.url).toContain("/api/buy/items");
    expect(call.url).toContain(`actorUserId=${ACTOR}`);
    const body = JSON.parse(call.body ?? "{}") as { assignedTo?: string };
    expect(body.assignedTo).toBe("9007199254740991");
    expect(typeof body.assignedTo).toBe("string");

    await getBuy(TOKEN, 0);
    expect(lastCall().url).toContain("/api/buy/items");
  });

  it("buy: store catalog GET and PUT", async () => {
    await getBuyStoreCatalog(TOKEN);
    expect(lastCall().url).toContain("/api/buy/stores");
    expect(lastCall().method).toBe("GET");

    await putBuyStoreCatalog(TOKEN, ["Costco", "Trader Joe's"]);
    expect(lastCall().url).toContain("/api/buy/stores");
    expect(lastCall().method).toBe("PUT");
    const body = JSON.parse(lastCall().body ?? "{}") as { stores?: string[] };
    expect(body.stores).toEqual(["Costco", "Trader Joe's"]);
  });

  it("buy: store catalog GET treats 404 as an empty catalog", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => new Response("not found", { status: 404, statusText: "Not Found" }))
    );
    const r = await getBuyStoreCatalog(TOKEN);
    expect(r.stores).toEqual([]);
    expect(r.catalogEnforced).toBe(false);
  });

  it("wishlist: POST sends owner as digit string", async () => {
    await postWishlistItem(TOKEN, ACTOR, { name: "Book", ownerUserId: ACTOR });
    const body = JSON.parse(lastCall().body ?? "{}") as { ownerUserId?: string };
    expect(body.ownerUserId).toBe(ACTOR);
    await getWishlist(TOKEN);
    expect(lastCall().url).toContain("/api/wishlist/items");
  });

  it("money: split and payment use string snowflakes", async () => {
    await postMoneyExpenseSplit(TOKEN, {
      name: "Groceries",
      amountInput: "50",
      paidBy: ACTOR,
      owedBy: "300002",
      percent: 50,
    });
    let body = JSON.parse(lastCall().body ?? "{}") as { paidBy?: string; owedBy?: string };
    expect(body.paidBy).toBe(ACTOR);
    expect(body.owedBy).toBe("300002");

    await postMoneyPayment(TOKEN, {
      amountInput: "10",
      paidBy: "300002",
      receivedBy: ACTOR,
    });
    body = JSON.parse(lastCall().body ?? "{}") as {
      paidBy?: string;
      owedBy?: string;
      receivedBy?: string;
    };
    expect(body.paidBy).toBe("300002");
    expect(body.receivedBy).toBe(ACTOR);

    await getMoneyTransactions(TOKEN);
    expect(lastCall().url).toContain("/api/money/transactions");

    await getMoneySummary(TOKEN, ACTOR, "300002");
    expect(lastCall().url).toContain("/api/money/summary");
  });

  it("budget: reads and mutations hit budget routes with actor", async () => {
    await getBudgetCategories(TOKEN);
    expect(lastCall().url).toContain("/api/budget/categories");

    await getBudgetAccounts(TOKEN, true);
    expect(lastCall().url).toContain("includeInactive=true");

    await getBudgetNotifications(TOKEN);
    expect(lastCall().url).toContain("/api/budget/notifications");
    expect(lastCall().url).not.toContain("/count");

    await getBudgetNotificationCount(TOKEN);
    expect(lastCall().url).toContain("/api/budget/notifications/count");

    await postBudgetTransaction(TOKEN, ACTOR, {
      type: "expense",
      amountInput: "12",
      spentByUserId: ACTOR,
      categoryId: 1,
    });
    expect(lastCall().url).toContain("/api/budget/transactions");
    expect(lastCall().url).toContain(`actorUserId=${ACTOR}`);

    await patchBudgetTransaction(TOKEN, ACTOR, 5, { accountId: 2 });
    expect(lastCall().method).toBe("PATCH");
    expect(JSON.parse(lastCall().body ?? "{}")).toMatchObject({ accountId: 2 });

    await putBudgetAccountOrder(TOKEN, ACTOR, [3, 1, 2]);
    expect(lastCall().method).toBe("PUT");
    expect(lastCall().url).toContain("/api/budget/accounts/order");
    expect(JSON.parse(lastCall().body ?? "{}")).toMatchObject({ accountIds: [3, 1, 2] });
  });

  it("calendar: range query and create", async () => {
    await getCalendarRange(TOKEN, "2026-07-01", "2026-07-31", undefined, "UTC");
    expect(lastCall().url).toContain("/api/calendar/range");
    expect(lastCall().url).toContain("timeZone=UTC");

    await postCalendarItem(TOKEN, {
      title: "Meet",
      start: "2026-07-10 14:00",
      timezone: "UTC",
    });
    expect(lastCall().url).toBe("http://localhost:5050/api/calendar/items");
  });

  it("undo: POST with actorUserId", async () => {
    await postUndo(TOKEN, ACTOR);
    expect(lastCall().method).toBe("POST");
    expect(lastCall().url).toContain("/api/undo");
    expect(lastCall().url).toContain(`actorUserId=${ACTOR}`);
  });

  it("delete buy sends bearer and actor", async () => {
    await deleteBuyItem(TOKEN, ACTOR, 42);
    expect(lastCall().method).toBe("DELETE");
    expect(lastCall().url).toContain("/api/buy/items/42");
    expect(lastCall().headers.Authorization).toBe(`Bearer ${TOKEN}`);
  });

  it("shares one in-flight refresh across simultaneous 401 retries", async () => {
    setSession("stale", "stale-refresh");
    let releaseRefresh!: (r: Response) => void;
    const refreshGate = new Promise<Response>((resolve) => {
      releaseRefresh = resolve;
    });
    let itemHits = 0;
    const { calls } = installRefreshFetch((call) => {
      if (isRefresh(call)) return refreshGate;
      if (isBuyItems(call)) {
        itemHits += 1;
        if (call.headers.Authorization === "Bearer stale") {
          return new Response("expired", { status: 401, statusText: "Unauthorized" });
        }
        return jsonResponse({ ok: true });
      }
      return jsonResponse({});
    });

    const results = Promise.all(
      Array.from({ length: 5 }, () => apiJson<{ ok: boolean }>("/api/buy/items", { token: "stale" }))
    );

    await tick();
    expect(itemHits).toBe(5);
    expect(calls.filter(isRefresh)).toHaveLength(1);

    releaseRefresh(jsonResponse(REFRESH_BODY));
    const settled = await results;

    expect(settled).toHaveLength(5);
    expect(settled.every((r) => r.ok)).toBe(true);
    expect(calls.filter(isRefresh)).toHaveLength(1);
    expect(itemHits).toBe(10);
    expect(localStorage.getItem(AUTH_STORAGE_TOKEN)).toBe("fresh-access");
    expect(localStorage.getItem(AUTH_STORAGE_REFRESH)).toBe("fresh-refresh");
  });

  it("a failed refresh clears the gate without looping and each request retries once", async () => {
    setSession("stale", "stale-refresh");
    let refreshCount = 0;
    let itemHits = 0;
    let itemAlways401 = false;
    installRefreshFetch((call) => {
      if (isRefresh(call)) {
        refreshCount += 1;
        if (refreshCount === 1) {
          return new Response("bad refresh", { status: 401, statusText: "Unauthorized" });
        }
        return jsonResponse(REFRESH_BODY);
      }
      if (isBuyItems(call)) {
        itemHits += 1;
        if (itemAlways401 || call.headers.Authorization === "Bearer stale") {
          return new Response("expired", { status: 401, statusText: "Unauthorized" });
        }
        return jsonResponse({ ok: true });
      }
      return jsonResponse({});
    });

    await expect(apiJson("/api/buy/items", { token: "stale" })).rejects.toThrow("401");
    expect(refreshCount).toBe(1);
    expect(itemHits).toBe(1);

    // Gate was cleared, so a later 401 refreshes again; this time it retries once.
    await expect(apiJson("/api/buy/items", { token: "stale" })).resolves.toMatchObject({ ok: true });
    expect(refreshCount).toBe(2);
    expect(itemHits).toBe(3);

    // A still-401 retry does not refresh a second time (_authRetry).
    itemAlways401 = true;
    await expect(apiJson("/api/buy/items", { token: "fresh-access" })).rejects.toThrow("401");
    expect(refreshCount).toBe(3);
    expect(itemHits).toBe(5);
  });

  it("does not refresh auth endpoints on 401", async () => {
    setSession("stale", "stale-refresh");
    const { calls } = installRefreshFetch((call) => {
      if (call.url.includes("/api/auth/")) {
        return new Response("denied", { status: 401, statusText: "Unauthorized" });
      }
      return jsonResponse({});
    });

    await expect(getAuthMe("stale")).rejects.toThrow("401");
    await expect(postAuthLogin("u", "p")).rejects.toThrow("401");

    expect(calls.filter(isRefresh)).toHaveLength(0);
  });

  it("drops a refresh response when the session was signed out mid-flight", async () => {
    setSession("stale", "stale-refresh");
    let releaseRefresh!: (r: Response) => void;
    const refreshGate = new Promise<Response>((resolve) => {
      releaseRefresh = resolve;
    });
    let itemHits = 0;
    installRefreshFetch((call) => {
      if (isRefresh(call)) return refreshGate;
      if (isBuyItems(call)) {
        itemHits += 1;
        return new Response("expired", { status: 401, statusText: "Unauthorized" });
      }
      return jsonResponse({});
    });
    const events: unknown[] = [];
    const onRefreshed = (e: Event) => events.push((e as CustomEvent).detail);
    window.addEventListener(AUTH_ACCESS_REFRESHED_EVENT, onRefreshed);
    try {
      const pending = apiJson("/api/buy/items", { token: "stale" });
      await tick();
      expect(itemHits).toBe(1);

      // Sign-out clears both keys and rotates the epoch while this refresh is still outstanding.
      rotateAuthEpoch();
      localStorage.removeItem(AUTH_STORAGE_TOKEN);
      localStorage.removeItem(AUTH_STORAGE_REFRESH);

      releaseRefresh(jsonResponse(REFRESH_BODY));
      await expect(pending).rejects.toThrow("401");

      expect(itemHits).toBe(1);
      expect(localStorage.getItem(AUTH_STORAGE_TOKEN)).toBeNull();
      expect(localStorage.getItem(AUTH_STORAGE_REFRESH)).toBeNull();
      expect(events).toHaveLength(0);
    } finally {
      window.removeEventListener(AUTH_ACCESS_REFRESHED_EVENT, onRefreshed);
    }
  });

  it("drops a stale refresh response when another context rotated the token", async () => {
    setSession("stale", "stale-refresh");
    let releaseRefresh!: (r: Response) => void;
    const refreshGate = new Promise<Response>((resolve) => {
      releaseRefresh = resolve;
    });
    installRefreshFetch((call) => {
      if (isRefresh(call)) return refreshGate;
      if (isBuyItems(call)) {
        return new Response("expired", { status: 401, statusText: "Unauthorized" });
      }
      return jsonResponse({});
    });
    const events: unknown[] = [];
    const onRefreshed = (e: Event) => events.push((e as CustomEvent).detail);
    window.addEventListener(AUTH_ACCESS_REFRESHED_EVENT, onRefreshed);
    try {
      const pending = apiJson("/api/buy/items", { token: "stale" });
      await tick();

      // Another tab rotated the session while this refresh was in flight.
      localStorage.setItem(AUTH_STORAGE_REFRESH, "rotated-elsewhere");
      localStorage.setItem(AUTH_STORAGE_TOKEN, "other-tab-access");

      releaseRefresh(jsonResponse(REFRESH_BODY));
      await expect(pending).rejects.toThrow("401");

      expect(localStorage.getItem(AUTH_STORAGE_REFRESH)).toBe("rotated-elsewhere");
      expect(localStorage.getItem(AUTH_STORAGE_TOKEN)).toBe("other-tab-access");
      expect(events).toHaveLength(0);
    } finally {
      window.removeEventListener(AUTH_ACCESS_REFRESHED_EVENT, onRefreshed);
    }
  });

  it("times out a hung refresh, clears the gate, and allows a later refresh", async () => {
    const timeoutAbort = new AbortController();
    const timeoutSpy = vi.spyOn(AbortSignal, "timeout").mockReturnValue(timeoutAbort.signal);
    try {
      setSession("stale", "stale-refresh");
      let refreshCount = 0;
      let itemHits = 0;
      const { calls } = installRefreshFetch((call) => {
        if (isRefresh(call)) {
          refreshCount += 1;
          if (refreshCount === 1) {
            return new Promise<Response>((_, reject) => {
              call.signal?.addEventListener("abort", () => reject(new Error("refresh aborted")));
            });
          }
          return jsonResponse(REFRESH_BODY);
        }
        if (isBuyItems(call)) {
          itemHits += 1;
          return call.headers.Authorization === `Bearer ${REFRESH_BODY.accessToken}`
            ? jsonResponse({ ok: true })
            : new Response("expired", { status: 401, statusText: "Unauthorized" });
        }
        return jsonResponse({});
      });

      const pending = apiJson("/api/buy/items", { token: "stale" });
      await tick();
      expect(calls.filter(isRefresh)).toHaveLength(1);
      expect(calls.filter(isRefresh)[0]?.signal).toBe(timeoutAbort.signal);
      expect(timeoutSpy).toHaveBeenCalledWith(8000);
      expect(itemHits).toBe(1);

      // The hung request is aborted at the refresh timeout, not left to the network.
      timeoutAbort.abort();
      await expect(pending).rejects.toThrow("401");
      expect(itemHits).toBe(1);
      expect(localStorage.getItem(AUTH_STORAGE_TOKEN)).toBe("stale");

      // Gate cleared, so a later 401 refreshes and retries again.
      await expect(apiJson<{ ok: boolean }>("/api/buy/items", { token: "stale" })).resolves.toMatchObject({
        ok: true,
      });
      expect(refreshCount).toBe(2);
      expect(itemHits).toBe(3);
    } finally {
      timeoutSpy.mockRestore();
    }
  });

  it("publishes the rotated pair on the cross-tab channel", async () => {
    await rotateHere();

    expect(moduleChannel().name).toBe("homebot-auth");
    expect(moduleChannel().posted).toEqual([
      { accessToken: "fresh-access", refreshToken: "fresh-refresh" },
    ]);
  });

  it("adopts a pair broadcast for a newer login", () => {
    setSession("old-access", "old-refresh", "epoch-old");
    // Another tab logged in: its write already landed in the storage every tab shares.
    setSession("tab2-access", "tab2-refresh", "epoch-new");

    const events: unknown[] = [];
    const onRefreshed = (e: Event) => events.push((e as CustomEvent).detail);
    window.addEventListener(AUTH_ACCESS_REFRESHED_EVENT, onRefreshed);
    try {
      const otherTab = new crossTab.FakeBroadcastChannel("homebot-auth");
      otherTab.postMessage({ accessToken: "tab2-access", refreshToken: "tab2-refresh" });
    } finally {
      window.removeEventListener(AUTH_ACCESS_REFRESHED_EVENT, onRefreshed);
    }

    expect(localStorage.getItem(AUTH_STORAGE_TOKEN)).toBe("tab2-access");
    expect(localStorage.getItem(AUTH_STORAGE_REFRESH)).toBe("tab2-refresh");
    expect(events).toEqual([{ accessToken: "tab2-access", refreshToken: "tab2-refresh" }]);
  });

  it("ignores a broadcast whose tokens do not match storage", () => {
    // A newer pair is already live here; a stale broadcast must not overwrite it.
    setSession("new-access", "new-refresh", "epoch-new");

    const events: unknown[] = [];
    const onRefreshed = (e: Event) => events.push((e as CustomEvent).detail);
    window.addEventListener(AUTH_ACCESS_REFRESHED_EVENT, onRefreshed);
    try {
      const otherTab = new crossTab.FakeBroadcastChannel("homebot-auth");
      otherTab.postMessage({ accessToken: "old-access", refreshToken: "old-refresh" });
    } finally {
      window.removeEventListener(AUTH_ACCESS_REFRESHED_EVENT, onRefreshed);
    }

    expect(events).toHaveLength(0);
    expect(localStorage.getItem(AUTH_STORAGE_TOKEN)).toBe("new-access");
    expect(localStorage.getItem(AUTH_STORAGE_REFRESH)).toBe("new-refresh");
  });

  it("ignores a broadcast after sign-out so a peer cannot revive the session", () => {
    setSession("old-access", "old-refresh", "epoch-old");
    // Sign-out rotates the epoch and clears both keys (AuthContext.clearSession).
    rotateAuthEpoch();
    localStorage.removeItem(AUTH_STORAGE_TOKEN);
    localStorage.removeItem(AUTH_STORAGE_REFRESH);

    const events: unknown[] = [];
    const onRefreshed = (e: Event) => events.push((e as CustomEvent).detail);
    window.addEventListener(AUTH_ACCESS_REFRESHED_EVENT, onRefreshed);
    try {
      const otherTab = new crossTab.FakeBroadcastChannel("homebot-auth");
      otherTab.postMessage({ accessToken: "tab2-access", refreshToken: "tab2-refresh" });
    } finally {
      window.removeEventListener(AUTH_ACCESS_REFRESHED_EVENT, onRefreshed);
    }

    expect(localStorage.getItem(AUTH_STORAGE_TOKEN)).toBeNull();
    expect(localStorage.getItem(AUTH_STORAGE_REFRESH)).toBeNull();
    expect(events).toHaveLength(0);
  });

  it("does not republish when it receives a pair from another tab", async () => {
    await rotateHere();
    expect(moduleChannel().posted).toHaveLength(1);

    // Another tab rotated within this login; the message only reaches local state.
    setSession("tab2-access", "tab2-refresh", EPOCH);
    const otherTab = new crossTab.FakeBroadcastChannel("homebot-auth");
    otherTab.postMessage({ accessToken: "tab2-access", refreshToken: "tab2-refresh" });

    expect(localStorage.getItem(AUTH_STORAGE_TOKEN)).toBe("tab2-access");
    expect(moduleChannel().posted).toHaveLength(1);
  });

  it("does not retry a 401 issued under an older login epoch", async () => {
    setSession("stale", "stale-refresh", "epoch-old");
    let releaseItem!: (r: Response) => void;
    const itemGate = new Promise<Response>((resolve) => {
      releaseItem = resolve;
    });
    const { calls } = installRefreshFetch((call) => {
      if (isRefresh(call)) return jsonResponse(REFRESH_BODY);
      if (isBuyItems(call)) return itemGate;
      return jsonResponse({});
    });

    const pending = apiJson("/api/buy/items", { token: "stale" });
    await tick();
    expect(calls.filter(isBuyItems)).toHaveLength(1);

    // Another tab signs in with a different account while this request is in flight.
    setSession("other-access", "other-refresh", "epoch-new");
    releaseItem(new Response("expired", { status: 401, statusText: "Unauthorized" }));

    await expect(pending).rejects.toThrow("401");
    expect(calls.filter(isRefresh)).toHaveLength(0);
    expect(localStorage.getItem(AUTH_STORAGE_REFRESH)).toBe("other-refresh");
  });

  it("rotateAuthEpoch stores a fresh epoch each time", () => {
    const first = rotateAuthEpoch();
    const second = rotateAuthEpoch();

    expect(first).not.toBe(second);
    expect(localStorage.getItem(AUTH_STORAGE_EPOCH)).toBe(second);
  });

  it("refreshes without a cross-tab channel when BroadcastChannel is absent", async () => {
    const globals = globalThis as unknown as { BroadcastChannel?: unknown };
    const saved = globals.BroadcastChannel;
    delete globals.BroadcastChannel;
    try {
      vi.resetModules();
      const fresh = await import("./api");
      const channelsBefore = crossTab.FakeBroadcastChannel.instances.length;
      setSession("stale", "stale-refresh");
      installRefreshFetch((call) => {
        if (isRefresh(call)) return jsonResponse(REFRESH_BODY);
        if (isBuyItems(call)) {
          return call.headers.Authorization === "Bearer stale"
            ? new Response("expired", { status: 401, statusText: "Unauthorized" })
            : jsonResponse({ ok: true });
        }
        return jsonResponse({});
      });

      await expect(fresh.apiJson("/api/buy/items", { token: "stale" })).resolves.toMatchObject({
        ok: true,
      });

      expect(localStorage.getItem(AUTH_STORAGE_TOKEN)).toBe("fresh-access");
      expect(localStorage.getItem(AUTH_STORAGE_REFRESH)).toBe("fresh-refresh");
      expect(crossTab.FakeBroadcastChannel.instances).toHaveLength(channelsBefore);
    } finally {
      globals.BroadcastChannel = saved;
    }
  });
});
