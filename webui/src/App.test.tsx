import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import App from "./App";
import { RouteLoadBoundary } from "./layout/AppShell";
import { AuthProvider } from "./auth/AuthContext";
import { CalendarZoneProvider } from "./calendar/CalendarZoneContext";
import { GuildRosterProvider } from "./hooks/GuildRosterContext";
import { NavVisibilityProvider } from "./nav/NavVisibilityContext";
import { ThemeProvider } from "./theme/ThemeProvider";
import { ToastProvider } from "./components/ToastProvider";
import { createHomeBotFetchMock } from "./test/fetchMock";

const budget = vi.hoisted(() => {
  let resolve!: () => void;
  const pending = new Promise<void>((done) => { resolve = done; });
  return { pending, resolve, loaded: vi.fn() };
});

vi.mock("./pages/BudgetPage", async () => {
  budget.loaded();
  await budget.pending;
  return { default: () => <h1>Budget test page</h1> };
});
vi.mock("./pages/DashboardPage", () => ({ default: () => <h1>Home test page</h1> }));

function renderRoute(path: string) {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <AuthProvider><GuildRosterProvider><ThemeProvider><NavVisibilityProvider>
        <CalendarZoneProvider><ToastProvider><App /></ToastProvider></CalendarZoneProvider>
      </NavVisibilityProvider></ThemeProvider></GuildRosterProvider></AuthProvider>
    </MemoryRouter>
  );
}

beforeEach(() => {
  localStorage.clear();
  budget.loaded.mockClear();
  vi.stubGlobal("fetch", createHomeBotFetchMock());
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  localStorage.clear();
});

it("redirects a hidden route without loading its page", async () => {
  localStorage.setItem("homebot-nav-hidden", JSON.stringify(["budget"]));
  renderRoute("/budget");
  expect(await screen.findByRole("heading", { name: "Home test page" })).toBeInTheDocument();
  expect(budget.loaded).not.toHaveBeenCalled();
});

it("keeps the shell mounted while a route loads", async () => {
  renderRoute("/login");
  expect(screen.getByRole("heading", { name: /welcome back/i })).toBeInTheDocument();
  const search = screen.getByRole("searchbox");
  fireEvent.click(screen.getAllByRole("link", { name: /budget/i })[0]);
  await waitFor(() => expect(budget.loaded).toHaveBeenCalled());
  expect(screen.getByRole("searchbox")).toBe(search);
  await act(async () => { budget.resolve(); });
  expect(await screen.findByRole("heading", { name: "Budget test page" })).toBeInTheDocument();
  expect(screen.getByRole("searchbox")).toBe(search);
});

it("renders the OAuth callback outside the shell", async () => {
  renderRoute("/oauth/callback?oauth_error=access_denied");
  expect(await screen.findByRole("heading", { name: /discord sign-in/i })).toBeInTheDocument();
  expect(screen.getByRole("alert")).toHaveTextContent(/access_denied/i);
  expect(screen.queryByRole("searchbox")).not.toBeInTheDocument();
});

it("shows a reload message instead of a blank page when a route chunk fails", () => {
  const consoleError = vi.spyOn(console, "error").mockImplementation(() => {});
  const Boom = () => {
    throw new Error("Failed to fetch dynamically imported module");
  };
  render(
    <RouteLoadBoundary>
      <Boom />
    </RouteLoadBoundary>
  );
  expect(screen.getByRole("alert")).toHaveTextContent(/this page could not load/i);
  expect(screen.getByRole("button", { name: "Reload" })).toBeInTheDocument();
  consoleError.mockRestore();
});
