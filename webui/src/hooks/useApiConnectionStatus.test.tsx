import { act, cleanup, renderHook } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useApiConnectionStatus } from "./useApiConnectionStatus";

const mocks = vi.hoisted(() => ({
  getHealth: vi.fn(),
  getMeta: vi.fn(),
  getBuyTagCatalog: vi.fn(),
  getApiBaseUrl: vi.fn(),
  getDefaultApiBaseUrl: vi.fn(),
  setApiBaseUrl: vi.fn(),
  subscribeApiBaseUrl: vi.fn(),
}));

vi.mock("../api", () => mocks);

let onlineValue = true;
let onLineSpy: ReturnType<typeof vi.spyOn>;

async function flush() {
  // Drains promise chains and React updates without firing the 45s interval.
  await act(async () => {
    await vi.advanceTimersByTimeAsync(0);
  });
}

function focusWindow() {
  act(() => {
    window.dispatchEvent(new Event("focus"));
  });
}

beforeEach(() => {
  vi.resetAllMocks();
  vi.useFakeTimers();
  vi.setSystemTime(new Date("2026-01-01T00:00:00Z"));
  onlineValue = true;
  onLineSpy = vi.spyOn(window.navigator, "onLine", "get").mockImplementation(() => onlineValue);

  mocks.getHealth.mockResolvedValue(undefined);
  mocks.getMeta.mockResolvedValue(undefined);
  mocks.getBuyTagCatalog.mockResolvedValue({});
  mocks.getApiBaseUrl.mockReturnValue("http://api.test");
  mocks.getDefaultApiBaseUrl.mockReturnValue("http://api.test");
  mocks.setApiBaseUrl.mockReturnValue(undefined);
  mocks.subscribeApiBaseUrl.mockReturnValue(() => {});
});

afterEach(() => {
  cleanup();
  onLineSpy.mockRestore();
  vi.useRealTimers();
});

describe("useApiConnectionStatus", () => {
  it("probes once on mount and settles up/ok when a token is present", async () => {
    const { result } = renderHook(() => useApiConnectionStatus("tok"));
    await flush();

    expect(mocks.getHealth).toHaveBeenCalledTimes(1);
    expect(mocks.getMeta).toHaveBeenCalledTimes(1);
    expect(mocks.getBuyTagCatalog).toHaveBeenCalledWith("tok");
    expect(result.current.status).toEqual({ phase: "up", auth: "ok" });
  });

  it("does not re-probe or flash checking on focus right after a healthy probe", async () => {
    const seen: string[] = [];
    const { result } = renderHook(() => {
      const r = useApiConnectionStatus("tok");
      seen.push(r.status.phase);
      return r;
    });
    await flush();
    expect(result.current.status).toEqual({ phase: "up", auth: "ok" });

    const callsAfterMount = mocks.getHealth.mock.calls.length;
    const seenAfterMount = seen.length;
    focusWindow();
    await flush();

    expect(mocks.getHealth).toHaveBeenCalledTimes(callsAfterMount);
    expect(result.current.status).toEqual({ phase: "up", auth: "ok" });
    expect(seen.slice(seenAfterMount)).not.toContain("checking");
  });

  it("probes again on focus once the freshness window has passed", async () => {
    const { result } = renderHook(() => useApiConnectionStatus("tok"));
    await flush();
    expect(mocks.getHealth).toHaveBeenCalledTimes(1);

    vi.setSystemTime(new Date("2026-01-01T00:00:31Z"));
    focusWindow();
    await flush();

    expect(mocks.getHealth).toHaveBeenCalledTimes(2);
    expect(result.current.status).toEqual({ phase: "up", auth: "ok" });
  });

  it("never lets a stale failing probe overwrite a newer successful one", async () => {
    let rejectFirst!: (error: Error) => void;
    mocks.getHealth.mockImplementationOnce(
      () =>
        new Promise((_resolve, reject) => {
          rejectFirst = reject;
        })
    );

    const { result } = renderHook(() => useApiConnectionStatus(""));
    await flush();
    expect(result.current.status).toEqual({ phase: "checking" });

    // Forced refresh bypasses the in-flight guard and supersedes the first probe.
    await act(async () => {
      await result.current.refresh();
    });
    expect(result.current.status).toEqual({ phase: "up", auth: "none" });

    await act(async () => {
      rejectFirst(new Error("late failure"));
      await vi.advanceTimersByTimeAsync(0);
    });

    expect(result.current.status).toEqual({ phase: "up", auth: "none" });
  });

  it("goes offline without a network call and probes again when back online", async () => {
    const { result } = renderHook(() => useApiConnectionStatus("tok"));
    await flush();
    expect(result.current.status).toEqual({ phase: "up", auth: "ok" });
    const callsAfterMount = mocks.getHealth.mock.calls.length;

    onlineValue = false;
    act(() => {
      window.dispatchEvent(new Event("offline"));
    });
    await flush();
    expect(result.current.status).toEqual({ phase: "offline" });
    expect(mocks.getHealth).toHaveBeenCalledTimes(callsAfterMount);

    onlineValue = true;
    act(() => {
      window.dispatchEvent(new Event("online"));
    });
    await flush();

    expect(mocks.getHealth).toHaveBeenCalledTimes(callsAfterMount + 1);
    expect(result.current.status).toEqual({ phase: "up", auth: "ok" });
  });
});
