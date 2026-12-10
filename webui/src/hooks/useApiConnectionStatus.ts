import { useCallback, useEffect, useRef, useState } from "react";
import {
  getApiBaseUrl,
  getBuyTagCatalog,
  getDefaultApiBaseUrl,
  getHealth,
  getMeta,
  setApiBaseUrl,
  subscribeApiBaseUrl,
} from "../api";

export type ApiConnectionStatus =
  | { phase: "checking" }
  | { phase: "offline" }
  | { phase: "down"; detail: string }
  | { phase: "up"; auth: "none" | "ok" | "bad" };

function looksLikeNetworkFailure(message: string): boolean {
  const m = message.toLowerCase();
  return (
    m.includes("failed to fetch") ||
    m.includes("networkerror") ||
    m.includes("network request failed") ||
    m.includes("load failed") ||
    m.includes("fetch failed")
  );
}

const STALE_PROBE_MS = 15_000;

/** Skip redundant background re-probes while the last probe just succeeded; forced refresh always probes. */
const HEALTHY_PROBE_MIN_INTERVAL_MS = 30_000;

/**
 * Polls public health/meta and, when a bearer token is set, probes an authenticated catalog read.
 */
export function useApiConnectionStatus(token: string) {
  const [status, setStatus] = useState<ApiConnectionStatus>({ phase: "checking" });
  const [apiBase, setApiBase] = useState(() => getApiBaseUrl());
  const tok = token.trim();
  const inFlightRef = useRef(false);
  const inFlightStartedAtRef = useRef(0);
  const seqRef = useRef(0);
  const phaseRef = useRef<ApiConnectionStatus["phase"]>("checking");
  const lastProbeAtRef = useRef(0);

  useEffect(() => subscribeApiBaseUrl(() => setApiBase(getApiBaseUrl())), []);

  const updateStatus = useCallback((next: ApiConnectionStatus) => {
    phaseRef.current = next.phase;
    setStatus(next);
  }, []);

  const run = useCallback(async (force = false) => {
    if (typeof navigator !== "undefined" && !navigator.onLine) {
      seqRef.current += 1;
      inFlightRef.current = false;
      updateStatus({ phase: "offline" });
      return;
    }
    if (
      !force &&
      phaseRef.current === "up" &&
      Date.now() - lastProbeAtRef.current < HEALTHY_PROBE_MIN_INTERVAL_MS
    ) {
      return;
    }
    if (!force && inFlightRef.current && Date.now() - inFlightStartedAtRef.current < STALE_PROBE_MS) {
      return;
    }
    inFlightRef.current = true;
    inFlightStartedAtRef.current = Date.now();
    const seq = ++seqRef.current;
    // Keep the last known status visible during a background refresh; only flash "checking" when we were not up.
    if (phaseRef.current !== "up") updateStatus({ phase: "checking" });
    try {
      try {
        await getHealth();
        if (seq !== seqRef.current) return;
        await getMeta();
        if (seq !== seqRef.current) return;
      } catch (e) {
        if (seq !== seqRef.current) return;
        const detail = e instanceof Error ? e.message : String(e);
        // Auto-heal stale saved API URL overrides by probing the inferred/build default once.
        if (looksLikeNetworkFailure(detail)) {
          const currentBase = getApiBaseUrl();
          const fallbackBase = getDefaultApiBaseUrl();
          if (fallbackBase !== currentBase) {
            try {
              const r = await fetch(`${fallbackBase}/api/health`);
              if (seq !== seqRef.current) return;
              if (r.ok) {
                setApiBaseUrl(fallbackBase);
                return;
              }
            } catch {
              if (seq !== seqRef.current) return;
              // Ignore and keep original error details below.
            }
          }
        }
        const tip = looksLikeNetworkFailure(detail)
          ? "\n\nTip: Check Settings → API server URL, LAN/firewall, and that HomeBot is running (e.g. port 5050)."
          : "";
        updateStatus({ phase: "down", detail: detail + tip });
        return;
      }
      if (!tok) {
        updateStatus({ phase: "up", auth: "none" });
        return;
      }
      try {
        await getBuyTagCatalog(tok);
        if (seq !== seqRef.current) return;
        updateStatus({ phase: "up", auth: "ok" });
      } catch {
        if (seq !== seqRef.current) return;
        updateStatus({ phase: "up", auth: "bad" });
      }
    } finally {
      if (seq === seqRef.current) {
        inFlightRef.current = false;
        lastProbeAtRef.current = Date.now();
      }
    }
  }, [tok, apiBase, updateStatus]);

  useEffect(() => {
    void run(true);
    const id = window.setInterval(() => void run(false), 45_000);

    const onFocus = () => void run(false);

    /** Mobile browsers often restore the tab without firing `window` focus; visibility is reliable. */
    const onVisibility = () => {
      if (document.visibilityState === "visible") void run(false);
    };

    // When offline, phase is not "up", so the freshness window does not block this probe.
    const onOnline = () => void run(false);

    const onOffline = () => {
      seqRef.current += 1;
      inFlightRef.current = false;
      updateStatus({ phase: "offline" });
    };

    window.addEventListener("focus", onFocus);
    document.addEventListener("visibilitychange", onVisibility);
    window.addEventListener("online", onOnline);
    window.addEventListener("offline", onOffline);

    return () => {
      seqRef.current += 1;
      inFlightRef.current = false;
      window.clearInterval(id);
      window.removeEventListener("focus", onFocus);
      document.removeEventListener("visibilitychange", onVisibility);
      window.removeEventListener("online", onOnline);
      window.removeEventListener("offline", onOffline);
    };
  }, [run]);

  const refresh = useCallback(() => run(true), [run]);

  return { status, refresh };
}
