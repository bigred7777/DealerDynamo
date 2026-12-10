import { describe, expect, it } from "vitest";
import { formatDate, formatUtcDate, isBeforeLocalDay, isBeforeUtcDay, isFutureUtcDay, utcDayOf, utcDayToInstant } from "./dates";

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

/** The viewer's local calendar day at `instant` in `timeZone`, as a local Date (how the page's injected "today" would read there). */
function localTodayIn(instant: string, timeZone: string): Date {
  const parts = new Intl.DateTimeFormat("en-US", { timeZone, year: "numeric", month: "numeric", day: "numeric" }).formatToParts(
    new Date(instant),
  );
  const part = (type: string) => Number(parts.find((p) => p.type === type)?.value);
  return new Date(part("year"), part("month") - 1, part("day"), 12, 0);
}

describe("the test time zone", () => {
  it("is pinned to America/New_York, whatever the shell's TZ is", () => {
    expect(Intl.DateTimeFormat().resolvedOptions().timeZone).toBe("America/New_York");
    expect(new Date("2026-12-10T00:00:00Z").getTimezoneOffset()).toBe(300);
  });
});

describe("formatUtcDate and isBeforeUtcDay (calendar days carried as midnight UTC)", () => {
  const trialEnd = "2026-12-10T00:00:00Z";

  it("shows the UTC calendar day, where the local reading of the same instant would be a day earlier", () => {
    expect(formatUtcDate(trialEnd)).toBe("10 Dec 2026");
    expect(formatDate(trialEnd)).toBe("9 Dec 2026");
    expect(formatUtcDate("not a date")).toBe("");
  });

  // The viewer's local day comes in as `today`, so other zones are exercised through injected values, not the process zone.
  it.each([
    // zone, instants on the viewer's 10 Dec (first and last minute), an instant on their 11 Dec
    ["America/New_York", ["2026-12-10T05:00:00Z", "2026-12-11T04:59:00Z"], "2026-12-11T05:00:00Z"],
    ["Pacific/Auckland", ["2026-12-09T11:00:00Z", "2026-12-10T10:59:00Z"], "2026-12-10T11:00:00Z"],
    ["Asia/Kolkata", ["2026-12-09T18:30:00Z", "2026-12-10T18:29:00Z"], "2026-12-10T18:30:00Z"],
    ["UTC", ["2026-12-10T00:00:00Z", "2026-12-10T23:59:00Z"], "2026-12-11T00:00:00Z"],
  ] as const)("gives a viewer in %s the same day and the same answer", (zone, onTheDay, nextDay) => {
    for (const instant of onTheDay) {
      const today = localTodayIn(instant, zone);
      expect(today.getDate()).toBe(10);
      expect(isBeforeUtcDay(trialEnd, today)).toBe(false);
    }
    const tomorrow = localTodayIn(nextDay, zone);
    expect(tomorrow.getDate()).toBe(11);
    expect(isBeforeUtcDay(trialEnd, tomorrow)).toBe(true);
    expect(formatUtcDate(trialEnd)).toBe("10 Dec 2026");
  });
});

describe("utcDayToInstant", () => {
  it("carries a date input's day as midnight UTC", () => {
    expect(utcDayToInstant("2027-01-15")).toBe("2027-01-15T00:00:00Z");
    expect(utcDayToInstant("2026-12-31")).toBe("2026-12-31T00:00:00Z");
  });

  it("gives undefined for an empty or impossible day", () => {
    expect(utcDayToInstant("")).toBeUndefined();
    expect(utcDayToInstant("2027-02-30")).toBeUndefined();
    expect(utcDayToInstant("15/01/2027")).toBeUndefined();
  });
});

describe("utcDayOf", () => {
  it("fills a date input from a stored calendar day by its UTC date, in every time zone", () => {
    expect(utcDayOf("2026-12-31T00:00:00Z")).toBe("2026-12-31");
    expect(utcDayOf("2027-01-05T23:30:00Z")).toBe("2027-01-05");
  });

  it("gives an empty string for a value that is not a date", () => {
    expect(utcDayOf("not a date")).toBe("");
  });
});

describe("isFutureUtcDay", () => {
  it("needs a day after the viewer's local today", () => {
    // 10 Dec 2026, 10 am in New York (the tests' zone).
    const now = new Date("2026-12-10T15:00:00Z");
    expect(isFutureUtcDay("2026-12-11", now)).toBe(true);
    expect(isFutureUtcDay("2026-12-10", now)).toBe(false);
    expect(isFutureUtcDay("2026-12-09", now)).toBe(false);
    expect(isFutureUtcDay("", now)).toBe(false);
  });

  it("also needs the day's midnight UTC to be ahead, as the server compares it with its own clock", () => {
    // 10 Dec 2026, 8 pm in New York, already 11 Dec 01:00 UTC: 11 Dec is after the viewer's day, but its midnight UTC has passed.
    const evening = new Date("2026-12-11T01:00:00Z");
    expect(isFutureUtcDay("2026-12-11", evening)).toBe(false);
    expect(isFutureUtcDay("2026-12-12", evening)).toBe(true);
  });
});
