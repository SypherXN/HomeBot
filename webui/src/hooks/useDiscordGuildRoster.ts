import { useEffect, useState } from "react";
import {
  getDiscordGuildMembers,
  type DiscordGuildMembersResponse,
} from "../api";

export type DiscordGuildRosterState = {
  data: DiscordGuildMembersResponse | null;
  loading: boolean;
  error: string | null;
};

const emptyRoster: DiscordGuildRosterState = { data: null, loading: false, error: null };
const loadingRoster: DiscordGuildRosterState = { ...emptyRoster, loading: true };

/** One GET /api/discord/guild/members per token change (shared across pickers on feature pages). */
export function useDiscordGuildRoster(token: string): DiscordGuildRosterState {
  const t = token.trim();
  const initial = t ? loadingRoster : emptyRoster;
  const [result, setResult] = useState({ token: t, state: initial });
  // Reset during render so consumers cannot observe the previous token's roster.
  if (result.token !== t) setResult({ token: t, state: initial });

  useEffect(() => {
    if (!t) return;

    const ac = new AbortController();
    void getDiscordGuildMembers(t, ac.signal).then(
      (data) => {
        if (!ac.signal.aborted) setResult({ token: t, state: { ...emptyRoster, data } });
      },
      (e: unknown) => {
        if (!ac.signal.aborted) {
          setResult({ token: t, state: { ...emptyRoster, error: e instanceof Error ? e.message : String(e) } });
        }
      }
    );

    return () => ac.abort();
  }, [t]);

  return result.token === t ? result.state : initial;
}
