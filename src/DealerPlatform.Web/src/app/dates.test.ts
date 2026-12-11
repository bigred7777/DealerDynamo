import { describe, expect, it } from "vitest";
import { accountState } from "./accountState";
import {
  earliestScheduledStartDay,
  formatInstant,
  firstUtcDayStartingFrom,
  formatDate,
  formatPeriodDate,
  formatUtcDate,
  isBeforeUtcDay,
  isFutureUtcDay,
  isSchedulableStartDay,
  localTomorrowInput,
  utcDayOf,
  utcDayStartInstant,
  utcDayToInstant,
} from "./dates";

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

describe("formatPeriodDate", () => {
  it("reads a start at 00:00 UTC by its UTC date and any other instant by the viewer's local date", () => {
    expect(formatPeriodDate("2026-12-10T00:00:00Z")).toBe("10 Dec 2026");
    // 9:30 pm on 9 Dec in New York.
    expect(formatPeriodDate("2026-12-10T02:30:00Z")).toBe("9 Dec 2026");
    expect(formatPeriodDate("2026-12-10T15:00:00Z")).toBe("10 Dec 2026");
    expect(formatPeriodDate("not a date")).toBe("");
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

describe("formatUtcDate and isBeforeUtcDay (calendar days carried as 23:59:59 UTC)", () => {
  const trialEnd = "2026-12-10T23:59:59Z";

  it("shows the UTC calendar day, where the local reading of the same instant could be another day", () => {
    expect(formatUtcDate(trialEnd)).toBe("10 Dec 2026");
    // Older data at midnight UTC reads 9 Dec in New York, and is still 10 Dec here.
    expect(formatUtcDate("2026-12-10T00:00:00Z")).toBe("10 Dec 2026");
    expect(formatDate("2026-12-10T00:00:00Z")).toBe("9 Dec 2026");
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
  it("carries a date input's day as the last second of that day in UTC", () => {
    expect(utcDayToInstant("2027-01-15")).toBe("2027-01-15T23:59:59Z");
    expect(utcDayToInstant("2026-12-31")).toBe("2026-12-31T23:59:59Z");
  });

  it("gives undefined for an empty or impossible day", () => {
    expect(utcDayToInstant("")).toBeUndefined();
    expect(utcDayToInstant("2027-02-30")).toBeUndefined();
    expect(utcDayToInstant("15/01/2027")).toBeUndefined();
  });
});

describe("utcDayOf", () => {
  it("fills a date input from a stored calendar day by its UTC date, in every time zone", () => {
    expect(utcDayOf("2026-12-31T23:59:59Z")).toBe("2026-12-31");
    expect(utcDayOf("2026-12-31T00:00:00Z")).toBe("2026-12-31");
  });

  it("gives an empty string for a value that is not a date", () => {
    expect(utcDayOf("not a date")).toBe("");
  });
});

describe("localTomorrowInput", () => {
  it("is the viewer's next local day, across month and year ends", () => {
    expect(localTomorrowInput(new Date(2026, 11, 10, 23, 30))).toBe("2026-12-11");
    expect(localTomorrowInput(new Date(2026, 11, 31, 0, 30))).toBe("2027-01-01");
  });
});

describe("isFutureUtcDay", () => {
  it("needs a day after the viewer's local today", () => {
    const today = new Date(2026, 11, 10, 10, 0);
    expect(isFutureUtcDay("2026-12-11", today)).toBe(true);
    expect(isFutureUtcDay("2026-12-10", today)).toBe(false);
    expect(isFutureUtcDay("2026-12-09", today)).toBe(false);
    expect(isFutureUtcDay("", today)).toBe(false);
  });

  it("accepts tomorrow late in the evening west of UTC", () => {
    // 10 Dec 2026, 8 pm in New York, already 11 Dec 01:00 UTC.
    expect(isFutureUtcDay("2026-12-11", new Date(2026, 11, 10, 20, 0))).toBe(true);
  });

  // Viewers in fixed December offsets: the instants are the real "now" at 00:30 and 23:30 on their 10 Dec 2026.
  it.each([
    ["Pacific/Honolulu (UTC-10)", "Pacific/Honolulu", ["2026-12-10T10:30:00Z", "2026-12-11T09:30:00Z"]],
    ["America/New_York (UTC-5)", "America/New_York", ["2026-12-10T05:30:00Z", "2026-12-11T04:30:00Z"]],
    ["UTC", "UTC", ["2026-12-10T00:30:00Z", "2026-12-10T23:30:00Z"]],
    ["Pacific/Auckland (UTC+13)", "Pacific/Auckland", ["2026-12-09T11:30:00Z", "2026-12-10T10:30:00Z"]],
  ] as const)("works for a viewer in %s at 00:30 and 23:30", (_label, zone, nows) => {
    for (const now of nows) {
      const localToday = localTodayIn(now, zone);
      expect(localToday.getDate()).toBe(10);
      const tomorrow = localTomorrowInput(localToday);
      expect(tomorrow).toBe("2026-12-11");
      expect(isFutureUtcDay(tomorrow, localToday)).toBe(true);
      expect(isFutureUtcDay("2026-12-10", localToday)).toBe(false);
      const instant = utcDayToInstant(tomorrow) ?? "";
      // The server refuses a trial end at or before its clock: this one is ahead of the real now.
      expect(new Date(instant).getTime()).toBeGreaterThan(new Date(now).getTime());
      expect(formatUtcDate(instant)).toBe("11 Dec 2026");
      const trial = { status: "Trial" as const, trialEndsAt: instant };
      expect(accountState(trial, localTodayIn(new Date(Date.parse(now) + 86_400_000).toISOString(), zone)).text).toBe(
        "Trial until 11 Dec 2026",
      );
      expect(accountState(trial, localTodayIn(new Date(Date.parse(now) + 2 * 86_400_000).toISOString(), zone)).text).toBe(
        "Trial ended 11 Dec 2026",
      );
    }
  });
});

describe("scheduled period starts (contract limits)", () => {
  it("carries a later day as the start of that day in UTC, and refuses an impossible day", () => {
    expect(utcDayStartInstant("2027-01-15")).toBe("2027-01-15T00:00:00Z");
    expect(utcDayStartInstant("2027-02-30")).toBeUndefined();
    expect(utcDayStartInstant("")).toBeUndefined();
    expect(formatUtcDate("2027-01-15T00:00:00Z")).toBe("15 Jan 2027");
  });

  // The earliest scheduled day for a viewer is the first UTC day starting at or after their next local midnight. Viewers in
  // other zones: their next local midnight as an instant, computed by hand for December (no daylight saving changes then).
  const cases: [string, string, string][] = [
    ["Honolulu (UTC-10) on 10 Dec", "2026-12-11T10:00:00Z", "2026-12-12"],
    ["New York (UTC-5) on 10 Dec", "2026-12-11T05:00:00Z", "2026-12-12"],
    ["London (UTC) on 10 Dec", "2026-12-11T00:00:00Z", "2026-12-11"],
    ["Sydney (UTC+11) on 11 Dec", "2026-12-11T13:00:00Z", "2026-12-12"],
    ["Kiritimati (UTC+14) on 11 Dec", "2026-12-11T10:00:00Z", "2026-12-12"],
  ];

  it.each(cases)("for a viewer in %s the earliest day starts after every instant of their day", (_, nextMidnight, earliest) => {
    const midnight = new Date(nextMidnight);
    expect(firstUtcDayStartingFrom(midnight)).toBe(earliest);
    const lastInstantOfToday = midnight.getTime() - 1;
    // The earliest day starts after the viewer's whole local today (late evening included)...
    expect(new Date(utcDayStartInstant(earliest) ?? "").getTime()).toBeGreaterThan(lastInstantOfToday);
    // ...and the day before it would already have started by the end of their day (it would land in the past).
    const before = new Date(new Date(`${earliest}T00:00:00Z`).getTime() - 86_400_000).toISOString().slice(0, 10);
    expect(new Date(`${before}T00:00:00Z`).getTime()).toBeLessThanOrEqual(lastInstantOfToday);
  });

  it("uses the viewer's local day (the tests run in New York)", () => {
    expect(earliestScheduledStartDay(new Date(2026, 11, 10, 0, 5))).toBe("2026-12-12");
    expect(earliestScheduledStartDay(new Date(2026, 11, 10, 23, 55))).toBe("2026-12-12");
    expect(isSchedulableStartDay("2026-12-12", new Date(2026, 11, 10, 9))).toBe(true);
    expect(isSchedulableStartDay("2026-12-11", new Date(2026, 11, 10, 9))).toBe(false);
    expect(isSchedulableStartDay("2026-02-30", new Date(2026, 0, 10, 9))).toBe(false);
    expect(isSchedulableStartDay("", new Date(2026, 11, 10, 9))).toBe(false);
  });
});

describe("formatInstant", () => {
  it("shows an instant in the viewer's zone with the zone named (tests run in New York)", () => {
    expect(formatInstant("2026-12-09T15:04:00Z")).toBe("9 Dec 2026, 10:04 AM EST");
    expect(formatInstant("not a date")).toBe("");
  });
});
