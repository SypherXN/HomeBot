import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import MealPlanPage from "./MealPlanPage";
import { AuthProvider, useAuth } from "../auth/AuthContext";
import { AUTH_STORAGE_ACTOR, AUTH_STORAGE_TOKEN } from "../auth/storageKeys";
import { createHomeBotFetchMock, jsonResponse, type RecordedFetch } from "../test/fetchMock";
import { deleteMealPlanEntry, deleteMealRecipe } from "../api";

function today(): string {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
}

const recipe = {
  id: 7,
  name: "Stale Soup",
  description: null,
  ingredients: [],
  instructions: null,
  servings: 4,
  tags: null,
  createdAt: "2026-01-01",
};
const entry = {
  id: 5,
  planDate: today(),
  mealSlot: "dinner",
  recipeId: 7,
  recipeName: "Stale Soup",
  customLabel: null,
  notes: null,
  calendarItemId: 9,
};

function Controls() {
  const { setToken, setActorUserId, clearSession } = useAuth();
  return (
    <>
      <button type="button" onClick={() => clearSession()}>
        sign out
      </button>
      <button type="button" onClick={() => { setToken("token-b"); setActorUserId("300002"); }}>
        sign in b
      </button>
    </>
  );
}

function renderPage() {
  return render(
    <MemoryRouter initialEntries={["/meals"]}>
      <AuthProvider>
        <MealPlanPage />
        <Controls />
      </AuthProvider>
    </MemoryRouter>
  );
}

function deferred() {
  let resolve!: () => void;
  const promise = new Promise<void>((done) => { resolve = done; });
  return { promise, resolve };
}

function stubFetch(opts: { failDelete?: boolean; deleteGate?: Promise<void>; nextLoadGate?: Promise<void> } = {}) {
  const base = createHomeBotFetchMock();
  const calls: RecordedFetch[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = (init?.method ?? "GET").toUpperCase();
      const authorization = new Headers(init?.headers).get("authorization") ?? "";
      const newSession = authorization === "Bearer token-b";
      calls.push({ url, method, headers: { authorization } });
      if (method === "GET" && newSession) await opts.nextLoadGate;
      if (url.includes("/api/meals/recipes") && method === "GET") {
        return jsonResponse({ recipes: newSession ? [{ ...recipe, name: "Fresh Stew" }] : [recipe] });
      }
      if (url.includes("/api/meals/plan") && method === "GET") {
        return jsonResponse({ entries: newSession ? [{ ...entry, recipeName: "Fresh Stew" }] : [entry] });
      }
      if (method === "DELETE") {
        await opts.deleteGate;
        return opts.failDelete ? jsonResponse({ error: "boom" }, 500) : jsonResponse({ ok: true });
      }
      return base(input, init);
    })
  );
  return calls;
}

describe("MealPlanPage", () => {
  beforeEach(() => {
    localStorage.setItem(AUTH_STORAGE_TOKEN, "token-a");
    localStorage.setItem(AUTH_STORAGE_ACTOR, "300001");
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    localStorage.clear();
  });

  it("drops the previous user's data after sign-out instead of keeping it", async () => {
    stubFetch();
    renderPage();
    await screen.findAllByText("Stale Soup");

    fireEvent.click(screen.getByText("sign out"));
    expect(screen.queryByText("Stale Soup")).toBeNull();
    expect(screen.getByText(/to plan meals/i)).toBeTruthy();

    // Sign back in while the next load never resolves: old data must not reappear.
    vi.stubGlobal("fetch", vi.fn(() => new Promise<Response>(() => {})));
    await act(async () => {
      fireEvent.click(screen.getByText("sign in b"));
    });
    expect(screen.queryByText("Stale Soup")).toBeNull();
  });

  it("shows an error and keeps the entry when delete fails", async () => {
    stubFetch({ failDelete: true });
    renderPage();
    await screen.findAllByText("Stale Soup");

    fireEvent.click(screen.getByLabelText("Remove from plan"));
    await waitFor(() => expect(screen.getByText(/boom/)).toBeTruthy());
    expect(screen.getByRole("button", { name: "Stale Soup" })).toBeTruthy();
    expect(screen.getByLabelText("Remove from plan")).toBeTruthy();
  });

  it("sends actorUserId on delete when an actor is set", async () => {
    const calls = stubFetch();
    renderPage();
    await screen.findAllByText("Stale Soup");

    fireEvent.click(screen.getByLabelText("Remove from plan"));
    await waitFor(() => expect(calls.some((c) => c.method === "DELETE")).toBe(true));
    const del = calls.find((c) => c.method === "DELETE")!;
    expect(del.url).toContain("/api/meals/plan/5");
    expect(del.url).toContain("actorUserId=300001");
  });

  it("omits actorUserId on delete when no actor is set", async () => {
    localStorage.removeItem(AUTH_STORAGE_ACTOR);
    const calls = stubFetch();
    renderPage();
    await screen.findAllByText("Stale Soup");

    fireEvent.click(screen.getByLabelText("Remove from plan"));
    await waitFor(() => expect(calls.some((c) => c.method === "DELETE")).toBe(true));
    expect(calls.find((c) => c.method === "DELETE")!.url).not.toContain("actorUserId");
  });

  it.each([
    ["plan", false],
    ["plan", true],
    ["recipes", false],
    ["recipes", true],
  ] as const)("ignores old %s delete completion after re-login (failed: %s)", async (path, failDelete) => {
    const del = deferred();
    const nextLoad = deferred();
    const calls = stubFetch({ failDelete, deleteGate: del.promise, nextLoadGate: nextLoad.promise });
    renderPage();
    await screen.findAllByText("Stale Soup");

    if (path === "plan") {
      fireEvent.click(screen.getByLabelText("Remove from plan"));
    } else {
      fireEvent.click(within(screen.getByRole("list")).getByText("Stale Soup"));
      fireEvent.click(screen.getByRole("button", { name: "Delete recipe" }));
    }
    expect(calls.find((call) => call.method === "DELETE")?.url).toContain(`/api/meals/${path}/`);

    fireEvent.click(screen.getByText("sign out"));
    fireEvent.click(screen.getByText("sign in b"));
    expect(calls.filter((call) => call.method === "GET" && call.headers.authorization === "Bearer token-b")).toHaveLength(2);
    expect(screen.queryByText("Stale Soup")).toBeNull();

    await act(async () => { del.resolve(); });
    expect(calls.filter((call) => call.method === "GET" && call.headers.authorization === "Bearer token-a")).toHaveLength(2);
    expect(screen.queryByText("Stale Soup")).toBeNull();
    expect(screen.queryByText(/boom|Deleted “Stale Soup”/)).toBeNull();

    await act(async () => { nextLoad.resolve(); });
    expect(screen.getByRole("button", { name: "Fresh Stew" })).toBeTruthy();
    expect(screen.queryByText("Stale Soup")).toBeNull();
  });

  it("closes and discards the create recipe draft on sign-out", async () => {
    stubFetch();
    renderPage();
    await screen.findAllByText("Stale Soup");
    fireEvent.click(screen.getByRole("button", { name: /new recipe/i }));
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Private draft" } });
    expect(screen.getByDisplayValue("Private draft")).toBeTruthy();

    fireEvent.click(screen.getByText("sign out"));
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.queryByRole("button", { name: "Save recipe" })).toBeNull();

    fireEvent.click(screen.getByText("sign in b"));
    await screen.findAllByText("Fresh Stew");
    expect(screen.queryByRole("dialog")).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: /new recipe/i }));
    expect(screen.queryByDisplayValue("Private draft")).toBeNull();
    expect((screen.getByRole("button", { name: "Save recipe" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("omits all-zero actors from both delete helpers", async () => {
    const calls = stubFetch();
    await deleteMealPlanEntry("token-a", entry.id, "00");
    await deleteMealRecipe("token-a", recipe.id, " +000 ");
    expect(calls.map((call) => new URL(call.url, "http://localhost").search)).toEqual(["", ""]);
  });

  it("does not repopulate rows from user A's late response after signing in as user B", async () => {
    const base = createHomeBotFetchMock();
    const planGates = new Map<string, (r: Response) => void>();
    vi.stubGlobal(
      "fetch",
      vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        const method = (init?.method ?? "GET").toUpperCase();
        const auth = new Headers(init?.headers).get("authorization") ?? "";
        if (method === "GET" && url.includes("/api/meals/recipes")) {
          const name = auth === "Bearer token-b" ? "Fresh Stew" : "Stale Soup";
          return Promise.resolve(jsonResponse({ recipes: [{ ...recipe, name }] }));
        }
        if (method === "GET" && url.includes("/api/meals/plan")) {
          return new Promise<Response>((resolve) => {
            planGates.set(auth, resolve);
          });
        }
        return base(input, init);
      })
    );

    renderPage();
    await waitFor(() => expect(planGates.has("Bearer token-a")).toBe(true));

    // Switch to user B while A's plan request is still in flight.
    fireEvent.click(screen.getByText("sign in b"));
    await waitFor(() => expect(planGates.has("Bearer token-b")).toBe(true));

    // A's late response must not be published even though B is signed in (grid is visible).
    await act(async () => {
      planGates.get("Bearer token-a")!(jsonResponse({ entries: [entry] }));
    });
    expect(screen.queryAllByText("Stale Soup")).toHaveLength(0);

    // B's own load still populates the page, proving the view is live (not hidden by !canAuth).
    await act(async () => {
      planGates.get("Bearer token-b")!(jsonResponse({ entries: [{ ...entry, recipeName: "Fresh Stew" }] }));
    });
    expect(await screen.findAllByText("Fresh Stew")).not.toHaveLength(0);
    expect(screen.queryAllByText("Stale Soup")).toHaveLength(0);
  });

  it("does not show a late load error after sign-out", async () => {
    const base = createHomeBotFetchMock();
    let rejectPlan: ((e: unknown) => void) | undefined;
    vi.stubGlobal(
      "fetch",
      vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        const method = (init?.method ?? "GET").toUpperCase();
        if (method === "GET" && url.includes("/api/meals/plan")) {
          return new Promise<Response>((_resolve, reject) => {
            rejectPlan = reject;
          });
        }
        if (method === "GET" && url.includes("/api/meals/recipes")) {
          return Promise.resolve(jsonResponse({ recipes: [recipe] }));
        }
        return base(input, init);
      })
    );

    renderPage();
    await waitFor(() => expect(rejectPlan).toBeDefined());

    fireEvent.click(screen.getByText("sign out"));
    expect(screen.queryByText(/late plan failure/)).toBeNull();

    // Signed out, the error banner sits outside the canAuth gate, so a late rejection would render
    // unless the catch also checks the session/sequence.
    await act(async () => {
      rejectPlan!(new Error("late plan failure"));
    });

    expect(screen.queryByText(/late plan failure/)).toBeNull();
    expect(screen.getByText(/to plan meals/i)).toBeTruthy();
  });
});
