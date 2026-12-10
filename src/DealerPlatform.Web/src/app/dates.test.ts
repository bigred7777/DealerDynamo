import { describe, expect, it } from "vitest";
import { formatDate, isBeforeLocalDay } from "./dates";

describe("formatDate", () => {
  it("writes day, short month and year in the viewer's local time", () => {
    expect(formatDate(new Date(2026, 11, 9, 15, 0))).toBe("9 Dec 2026");
    expect(formatDate(new Date(2027, 8, 30))).toBe("30 Sep 2027");
    expect(formatDate(new Date(2027, 0, 1))).toBe("1 Jan 2027");
  });

  it("reads an ISO string from the API", () => {
    expect(formatDate("2026-12-09T12:00:00Z")).toBe("9 Dec 2026");
  });

  it("gives an empty string for a value that is not a date", () => {
    expect(formatDate("not a date")).toBe("");
  });
});

describe("isBeforeLocalDay", () => {
  const today = new Date(2026, 11, 10, 9, 0);

  it("compares local calendar days, not times", () => {
    expect(isBeforeLocalDay(new Date(2026, 11, 9, 23, 59), today)).toBe(true);
    expect(isBeforeLocalDay(new Date(2026, 11, 10, 0, 0), today)).toBe(false);
    expect(isBeforeLocalDay(new Date(2026, 11, 10, 23, 59), today)).toBe(false);
    expect(isBeforeLocalDay(new Date(2025, 11, 31), today)).toBe(true);
    expect(isBeforeLocalDay(new Date(2027, 0, 1), today)).toBe(false);
  });
});
