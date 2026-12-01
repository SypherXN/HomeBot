import { act, renderHook, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { useDiscordGuildRoster } from "./useDiscordGuildRoster";
import { jsonResponse } from "../test/fetchMock";

const roster = (member: string) => ({
  available: true,
  reason: null,
  guildId: "1",
  members: [{ userId: member, username: member, displayName: member }],
});

afterEach(() => {
  vi.unstubAllGlobals();
});

it("never exposes the previous token's roster", async () => {
  const pending: ((r: Response) => void)[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn(
      () =>
        new Promise<Response>((resolve) => {
          pending.push(resolve);
        })
    )
  );

  const { result, rerender } = renderHook(
    ({ token }: { token: string }) => useDiscordGuildRoster(token),
    { initialProps: { token: "token-a" } }
  );
  expect(result.current).toEqual({ data: null, loading: true, error: null });
  expect(pending).toHaveLength(1);

  rerender({ token: "token-b" });
  // The new token starts clean instead of showing token A's roster.
  expect(result.current).toEqual({ data: null, loading: true, error: null });
  expect(pending).toHaveLength(2);

  // Token A answering late must be dropped, not adopted.
  await act(async () => {
    pending[0](jsonResponse(roster("alice")));
  });
  expect(result.current.data).toBeNull();
  expect(result.current.loading).toBe(true);

  await act(async () => {
    pending[1](jsonResponse(roster("bob")));
  });
  await waitFor(() => expect(result.current.loading).toBe(false));
  expect(result.current.data?.members[0]?.username).toBe("bob");
  expect(result.current.error).toBeNull();
});

it("clears the roster when the token is emptied", async () => {
  vi.stubGlobal("fetch", vi.fn(async () => jsonResponse(roster("alice"))));
  const { result, rerender } = renderHook(
    ({ token }: { token: string }) => useDiscordGuildRoster(token),
    { initialProps: { token: "token-a" } }
  );
  await waitFor(() => expect(result.current.data?.members[0]?.username).toBe("alice"));

  rerender({ token: "  " });
  expect(result.current).toEqual({ data: null, loading: false, error: null });
});
