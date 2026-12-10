import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import CalendarPage from "./CalendarPage";
import type { CalendarRangeItem } from "../api";
import { AuthProvider } from "../auth/AuthContext";
import { CalendarZoneProvider } from "../calendar/CalendarZoneContext";
import { GuildRosterProvider } from "../hooks/GuildRosterContext";
import { ToastProvider } from "../components/ToastProvider";
import { AUTH_STORAGE_ACTOR, AUTH_STORAGE_TOKEN } from "../auth/storageKeys";
import { createHomeBotFetchMock, jsonResponse } from "../test/fetchMock";

function rangeEvent(id: number, title: string, ymd: string): CalendarRangeItem {
  return {
    id,
    title,
    type: "event",
    allDay: true,
    reminderText: "",
    recurrenceText: "",
    recurrence: "",
    hasLink: false,
    instanceStartUtc: `${ymd}T12:00:00Z`,
    isRecurringInstance: false,
  };
}

function renderPage() {
  return render(
    <MemoryRouter initialEntries={["/calendar?date=2026-06-15"]}>
      <AuthProvider>
        <GuildRosterProvider>
          <CalendarZoneProvider>
            <ToastProvider>
              <CalendarPage />
            </ToastProvider>
          </CalendarZoneProvider>
        </GuildRosterProvider>
      </AuthProvider>
    </MemoryRouter>
  );
}

type PendingRange = {
  url: string;
  resolve: (r: Response) => void;
  reject: (e: unknown) => void;
};

function stubDeferredRange() {
  const base = createHomeBotFetchMock();
  const pending: PendingRange[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes("/api/calendar/range")) {
        return new Promise<Response>((resolve, reject) => {
          pending.push({ url, resolve, reject });
        });
      }
      return base(input, init);
    })
  );
  return pending;
}

function fromOf(request: PendingRange): string {
  return new URL(request.url).searchParams.get("from") ?? "";
}

describe("CalendarPage — month navigation races", () => {
  beforeEach(() => {
    vi.stubEnv("VITE_API_BASE_URL", "http://localhost:5050");
    localStorage.setItem(AUTH_STORAGE_TOKEN, "calendar-test-token");
    localStorage.setItem(AUTH_STORAGE_ACTOR, "300001");
    // Pin the zone so fixed event dates map to the same month grid.
    localStorage.setItem("homebot.webui.viewerTimeZone", "UTC");
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.unstubAllEnvs();
    localStorage.clear();
  });

  it("keeps the newer month's events when an older range request resolves last", async () => {
    const pending = stubDeferredRange();
    renderPage();

    await waitFor(() => expect(pending).toHaveLength(1));
    const initialFrom = fromOf(pending[0]);

    // June 15 → previous month is May 2026; May 15 and June 1 both live in May's 6×7 grid
    // (June 1 is a trailing-week cell), so a leaked stale row would actually render.
    fireEvent.click(screen.getByRole("button", { name: "Previous" }));
    await waitFor(() => expect(pending).toHaveLength(2));
    expect(fromOf(pending[1])).not.toBe(initialFrom);

    const stale = pending[0];
    const fresh = pending[1];

    await act(async () => {
      fresh.resolve(jsonResponse([rangeEvent(31, "Fresh month", "2026-05-15")]));
    });
    expect(await screen.findByText("Fresh month")).toBeInTheDocument();

    await act(async () => {
      stale.resolve(jsonResponse([rangeEvent(21, "Stale month", "2026-06-01")]));
    });

    await waitFor(() => expect(screen.queryByText("Stale month")).toBeNull());
    expect(screen.getByText("Fresh month")).toBeInTheDocument();
  });

  it("does not replace the newer range or surface an error when an older range request rejects last", async () => {
    const pending = stubDeferredRange();
    renderPage();

    await waitFor(() => expect(pending).toHaveLength(1));
    fireEvent.click(screen.getByRole("button", { name: "Previous" }));
    await waitFor(() => expect(pending).toHaveLength(2));

    const stale = pending[0];
    const fresh = pending[1];

    await act(async () => {
      fresh.resolve(jsonResponse([rangeEvent(31, "Fresh month", "2026-05-15")]));
    });
    expect(await screen.findByText("Fresh month")).toBeInTheDocument();

    await act(async () => {
      stale.reject(new Error("stale range failed"));
    });

    await waitFor(() => expect(screen.queryByText(/stale range failed/)).toBeNull());
    expect(screen.getByText("Fresh month")).toBeInTheDocument();
  });
});
