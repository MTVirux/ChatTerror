import { describe, expect, it } from "vitest";
import { HOUR, daySpans, formatCount, hourLabel, hourStart, nearestIndex, niceMax, seriesPaths, statsResult, type Stats } from "./stats";

const totals = { frames: 120, tells: 8, rejected: 0, pushes: 5, pushFailures: 0, installs: 3, devices: 4 };

function hoursFrom(start: number, count = 168): number[] {
  return Array.from({ length: count }, (_, i) => start + i * HOUR);
}

const stats: Stats = {
  updatedAt: 1762430400000,
  hour: totals,
  day: totals,
  week: totals,
  hourly: hoursFrom(1762430400000 - 168 * HOUR).map((start) => ({ start, frames: 0, tells: 0, rejected: 0, pushes: 0, pushFailures: 0 })),
};

describe("statsResult", () => {
  it("accepts a stats body", () => {
    expect(statsResult(200, stats)).toEqual({ kind: "ok", stats });
  });

  it("knows when the relay turned stats off", () => {
    expect(statsResult(404, { error: "statsDisabled" })).toEqual({ kind: "off" });
  });

  it("reports rate limits", () => {
    expect(statsResult(429, { error: "rateLimited" })).toEqual({ kind: "rateLimited" });
  });

  it("treats anything else as an error", () => {
    expect(statsResult(404, null)).toEqual({ kind: "error" });
    expect(statsResult(500, { error: "statsDisabled" })).toEqual({ kind: "error" });
    expect(statsResult(200, { updatedAt: 1 })).toEqual({ kind: "error" });
    expect(statsResult(200, null)).toEqual({ kind: "error" });
  });
});

describe("formatCount", () => {
  it("writes small numbers in full and big ones compact", () => {
    expect(formatCount(0, "en-US")).toBe("0");
    expect(formatCount(1284, "en-US")).toBe("1,284");
    expect(formatCount(12_900, "en-US")).toBe("12.9K");
    expect(formatCount(1_250_000, "en-US")).toBe("1.3M");
  });
});

describe("hour labels", () => {
  const start = new Date(2026, 10, 5, 13).getTime();

  it("names the day and the hour range", () => {
    expect(hourLabel(start, "en-GB")).toBe("Thu 5 Nov, 13:00-14:00");
  });

  it("names the day and the start of the hour", () => {
    expect(hourStart(start, "en-GB")).toBe("Thu 5 Nov, 13:00");
  });
});

describe("niceMax", () => {
  it("rounds up to a clean gridline", () => {
    expect(niceMax(0)).toBe(1);
    expect(niceMax(1)).toBe(1);
    expect(niceMax(2)).toBe(2);
    expect(niceMax(7)).toBe(10);
    expect(niceMax(100)).toBe(100);
    expect(niceMax(120)).toBe(200);
    expect(niceMax(4100)).toBe(5000);
  });
});

describe("daySpans", () => {
  it("splits a week of hours into local days", () => {
    const spans = daySpans(hoursFrom(new Date(2026, 10, 5, 14).getTime()), "en-US");
    expect(spans.map((s) => s.label)).toEqual(["Thu", "Fri", "Sat", "Sun", "Mon", "Tue", "Wed", "Thu"]);
    expect(spans[0]).toMatchObject({ from: 0, to: 10 });
    expect(spans[1]).toMatchObject({ from: 10, to: 34 });
    expect(spans.at(-1)).toMatchObject({ from: 154, to: 168 });
  });

  it("starts a full day when the week begins at midnight", () => {
    const spans = daySpans(hoursFrom(new Date(2026, 10, 9).getTime()), "en-US");
    expect(spans).toHaveLength(7);
    expect(spans.every((s) => s.to - s.from === 24)).toBe(true);
  });
});

describe("nearestIndex", () => {
  it("snaps a position to the closest hour", () => {
    expect(nearestIndex(0, 100, 11)).toBe(0);
    expect(nearestIndex(14, 100, 11)).toBe(1);
    expect(nearestIndex(16, 100, 11)).toBe(2);
    expect(nearestIndex(100, 100, 11)).toBe(10);
  });

  it("stays inside the chart", () => {
    expect(nearestIndex(-30, 100, 11)).toBe(0);
    expect(nearestIndex(500, 100, 11)).toBe(10);
    expect(nearestIndex(50, 0, 11)).toBe(0);
  });
});

describe("seriesPaths", () => {
  it("draws the line and closes the area on the baseline", () => {
    const { line, area } = seriesPaths([0, 5, 10], 10, { left: 0, top: 0, width: 20, height: 10 });
    expect(line).toBe("M0,10L10,5L20,0");
    expect(area).toBe("M0,10L10,5L20,0L20,10L0,10Z");
  });

  it("offsets into its box", () => {
    expect(seriesPaths([1, 1], 2, { left: 30, top: 20, width: 100, height: 40 }).line).toBe("M30,40L130,40");
  });
});
