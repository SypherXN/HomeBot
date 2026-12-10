import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { AuthProvider } from "../auth/AuthContext";
import { AUTH_STORAGE_ACTOR, AUTH_STORAGE_TOKEN, AUTH_STORAGE_WEB_USERNAME } from "../auth/storageKeys";
import { CalendarZoneProvider } from "../calendar/CalendarZoneContext";
import { NavVisibilityProvider } from "../nav/NavVisibilityContext";
import { createHomeBotFetchMock, jsonResponse } from "../test/fetchMock";
import { ThemeProvider } from "../theme/ThemeProvider";
import SettingsPage from "./SettingsPage";

afterEach(() => {
  cleanup();
  localStorage.clear();
  vi.unstubAllGlobals();
});

it.each([
  { mode: "web", username: "alice", disabled: true },
  { mode: "static-token", username: "", disabled: false },
])("shows the actor ID with the right controls in $mode mode", async ({ username, disabled }) => {
  localStorage.setItem(AUTH_STORAGE_TOKEN, "test-token");
  localStorage.setItem(AUTH_STORAGE_ACTOR, "300001");
  localStorage.setItem(AUTH_STORAGE_WEB_USERNAME, username);
  const fetchMock = createHomeBotFetchMock();
  vi.stubGlobal("fetch", (input: RequestInfo | URL, init?: RequestInit) =>
    String(input).includes("/api/discord/guild/members")
      ? Promise.resolve(jsonResponse({
          available: true,
          members: [{ userId: "300001", username: "alice", displayName: "Alice" }],
          guildId: "1",
        }))
      : fetchMock(input, init)
  );

  render(
    <MemoryRouter>
      <AuthProvider>
        <ThemeProvider>
          <NavVisibilityProvider>
            <CalendarZoneProvider>
              <SettingsPage />
            </CalendarZoneProvider>
          </NavVisibilityProvider>
        </ThemeProvider>
      </AuthProvider>
    </MemoryRouter>
  );

  const roster = await screen.findByRole("combobox", { name: "Server roster" });
  const actor = screen.getByRole("textbox", { name: "actorUserId" });
  const useMe = screen.getByRole("button", { name: "Use me (actor)" });
  expect(actor).toHaveValue("300001");
  if (disabled) {
    expect(actor).toBeDisabled();
    expect(roster).toBeDisabled();
    expect(useMe).toBeDisabled();
    expect(screen.getByText(/it comes from your signed-in account/)).toBeInTheDocument();
  } else {
    expect(actor).toBeEnabled();
    expect(roster).toBeEnabled();
    expect(useMe).toBeEnabled();
    expect(screen.getByText("When required:")).toBeInTheDocument();
    fireEvent.change(actor, { target: { value: "300002" } });
    expect(actor).toHaveValue("300002");
  }
});
