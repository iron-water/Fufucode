import { describe, expect, it } from "bun:test";
import { computeNextRunMs } from "../src/shared/schedules";

describe("workflow schedule calculation", () => {
  it("computes daily next run preserving future today vs tomorrow", () => {
    const morning = new Date(2026, 5, 10, 8, 30, 0, 0).getTime();
    const nextSameDay = computeNextRunMs(
      { id: "1", enabled: true, mode: "daily", time: "09:00" },
      morning
    )!;
    expect(new Date(nextSameDay).getDate()).toBe(10);
    expect(new Date(nextSameDay).getHours()).toBe(9);

    const afternoon = new Date(2026, 5, 10, 14, 0, 0, 0).getTime();
    const nextDay = computeNextRunMs(
      { id: "1", enabled: true, mode: "daily", time: "09:00" },
      afternoon
    )!;
    expect(new Date(nextDay).getDate()).toBe(11);
  });

  it("clamps monthly day 31 in short months cleanly", () => {
    const jan31Night = new Date(2026, 0, 31, 23, 0, 0, 0).getTime();
    const nextFeb = computeNextRunMs(
      { id: "2", enabled: true, mode: "monthly", time: "09:00", dayOfMonth: 31 },
      jan31Night
    )!;
    const d = new Date(nextFeb);
    expect(d.getMonth()).toBe(1); // February (0-indexed)
    expect(d.getDate()).toBe(28); // 2026 non-leap year clamped to Feb 28
  });

  it("computes yearly leap-day clamping safely", () => {
    const afterFeb2026 = new Date(2026, 2, 1, 10, 0, 0, 0).getTime();
    const next = computeNextRunMs(
      { id: "3", enabled: true, mode: "yearly", time: "10:00", month: 2, dayOfMonth: 29 },
      afterFeb2026
    )!;
    const d = new Date(next);
    expect(d.getFullYear()).toBe(2027);
    expect(d.getMonth()).toBe(1);
    expect(d.getDate()).toBe(28);
  });
});
