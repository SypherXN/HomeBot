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

  useEffect(() => subscribeApiBaseUrl(() => setApiBase(getApiBaseUrl())), []);

  const run = useCallback(async (force = false) => {
    if (typeof navigator !== "undefined" && !navigator.onLine) {
      seqRef.current += 1;
      inFlightRef.current = false;
      setStatus({ phase: "offline" });
      return;
    }
    if (!force && inFlightRef.current && Date.now() - inFlightStartedAtRef.current < STALE_PROBE_MS) {
      return;
    }
    inFlightRef.current = true;
    inFlightStartedAtRef.current = Date.now();
    const seq = ++seqRef.current;
    setStatus({ phase: "checking" });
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
        setStatus({ phase: "down", detail: detail + tip });
        return;
      }
      if (!tok) {
        setStatus({ phase: "up", auth: "none" });
        return;
      }
      try {
        await getBuyTagCatalog(tok);
        if (seq !== seqRef.current) return;
        setStatus({ phase: "up", auth: "ok" });
      } catch {
        if (seq !== seqRef.current) return;
        setStatus({ phase: "up", auth: "bad" });
      }
    } finally {
      if (seq === seqRef.current) {
        inFlightRef.current = false;
      }
    }
  }, [tok, apiBase]);

  useEffect(() => {
    void run(true);
    const id = window.setInterval(() => void run(false), 45_000);

    const onFocus = () => void run(true);

    /** Mobile browsers often restore the tab without firing `window` focus; visibility is reliable. */
    const onVisibility = () => {
      if (document.visibilityState === "visible") void run(true);
    };

    const onOnline = () => void run(true);

    const onOffline = () => {
      seqRef.current += 1;
      inFlightRef.current = false;
      setStatus({ phase: "offline" });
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
