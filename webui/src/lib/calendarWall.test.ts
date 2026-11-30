import { describe, expect, it } from "vitest";
import { utcIsoZToWallStorage } from "./calendarWall";

describe("utcIsoZToWallStorage", () => {
  it("uses the T wall form in the event zone so a non-UTC drop is not stored as UTC", () => {
    // 10:00Z is 19:00 JST; the server reads the T form as wall time in the event's zone.
    expect(utcIsoZToWallStorage("2026-07-10T10:00:00Z", "Asia/Tokyo")).toBe("2026-07-10T19:00");
    expect(utcIsoZToWallStorage("2026-07-10T10:00:00Z", "UTC")).toBe("2026-07-10T10:00");
  });
});
