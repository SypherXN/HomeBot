import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import ItemDetailModal from "./ItemDetailModal";
import {
  getCalendarItemDetail,
  patchCalendarItem,
  patchCalendarRecurringInstance,
  postCalendarCompleteInstance,
} from "../api";

vi.mock("../api", () => ({
  getCalendarItemDetail: vi.fn(),
  patchCalendarItem: vi.fn().mockResolvedValue({}),
  patchCalendarRecurringInstance: vi.fn().mockResolvedValue({}),
  deleteCalendarInstanceOverrides: vi.fn(),
  deleteCalendarItem: vi.fn(),
  postCalendarCompleteInstance: vi.fn(),
  postCalendarItemComplete: vi.fn(),
  postCalendarOmitInstance: vi.fn(),
}));
vi.mock("../hooks/GuildRosterContext", () => ({ useGuildRoster: () => ({ data: null }) }));
vi.mock("../components/DiscordMemberSelect", () => ({ default: () => null }));
vi.mock("./CalendarReminderSelect", () => ({ default: () => null }));
vi.mock("./RecurrenceEditor", () => ({ default: () => null }));

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe("calendar detail undo eligibility", () => {
  it.each([
    { recurring: false, message: "Saved.", logged: false },
    { recurring: true, message: "Saved this occurrence.", logged: true },
  ])("distinguishes ordinary and occurrence saves: $message", async ({ recurring, message, logged }) => {
    vi.mocked(getCalendarItemDetail).mockResolvedValue({
      title: "Meeting",
      type: "event",
      start: "2026-11-30T09:00:00",
      end: "",
      timezone: "UTC",
      description: "",
      notes: "",
      link: "",
      allDay: false,
      reminder: "",
      recurrence: "",
      assignedTo: "",
    } as Awaited<ReturnType<typeof getCalendarItemDetail>>);
    const onSuccess = vi.fn();
    render(
      <ItemDetailModal
        open
        itemId={1}
        isRecurringInstance={recurring}
        instanceStartUtc={recurring ? "2026-11-30T09:00:00Z" : null}
        token="token"
        actorUserId="123"
        onClose={vi.fn()}
        onChanged={vi.fn()}
        onError={vi.fn()}
        onSuccess={onSuccess}
      />
    );
    const save = await screen.findByRole("button", { name: "Save changes" });
    await waitFor(() => expect(save).not.toBeDisabled());
    fireEvent.click(save);
    await waitFor(() => expect(onSuccess).toHaveBeenCalledWith(message, logged));
    expect(recurring ? patchCalendarRecurringInstance : patchCalendarItem).toHaveBeenCalledOnce();
  });

  it.each([
    {
      alreadyCompleted: false,
      logged: true,
      confirmText: "Mark only this day complete? The series stays active. You can Undo.",
    },
    {
      alreadyCompleted: true,
      logged: false,
      confirmText: "Mark only this day complete? The series stays active.",
    },
  ])("offers Undo for 'Complete this day' only when it logs: alreadyCompleted=$alreadyCompleted", async ({ alreadyCompleted, logged, confirmText }) => {
    vi.mocked(getCalendarItemDetail).mockResolvedValue({
      title: "Standup",
      type: "event",
      start: "2026-11-30T09:00:00",
      end: "",
      timezone: "UTC",
      description: "",
      notes: "",
      link: "",
      allDay: false,
      reminder: "",
      recurrence: "FREQ=DAILY",
      assignedTo: "",
    } as Awaited<ReturnType<typeof getCalendarItemDetail>>);
    vi.mocked(postCalendarCompleteInstance).mockResolvedValue({ ok: true, id: 7 } as never);
    const confirmSpy = vi.spyOn(window, "confirm").mockReturnValue(true);
    const onSuccess = vi.fn();
    render(
      <ItemDetailModal
        open
        itemId={1}
        isRecurringInstance
        isInstanceCompleted={alreadyCompleted}
        instanceStartUtc="2026-11-30T09:00:00Z"
        token="token"
        actorUserId="123"
        onClose={vi.fn()}
        onChanged={vi.fn()}
        onError={vi.fn()}
        onSuccess={onSuccess}
      />
    );
    const completeDay = await screen.findByRole("button", { name: "Complete this day" });
    fireEvent.click(completeDay);
    expect(confirmSpy).toHaveBeenCalledWith(confirmText);
    await waitFor(() => expect(onSuccess).toHaveBeenCalledWith("This occurrence was marked complete.", logged));
    expect(postCalendarCompleteInstance).toHaveBeenCalledOnce();
    confirmSpy.mockRestore();
  });
});
