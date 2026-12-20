import { describe, expect, it } from "vitest";
import { formatDay, formatStoreDate, formatStoreDateTime, formatStoreTime, isKnownZone, storeDayRange, storeToday, waitedFor, zoneName } from "./crmTime";

const eastern = "America/New_York";
const pacific = "America/Los_Angeles";

describe("crmTime", () => {
  it("Store_today_is_the_store_s_calendar_day_across_midnight_UTC", () => {
    expect(storeToday(new Date("2026-12-19T03:30:00Z"), eastern)).toBe("2026-12-18");
    expect(storeToday(new Date("2026-12-19T05:30:00Z"), eastern)).toBe("2026-12-19");
    expect(storeToday(new Date("2026-12-19T07:30:00Z"), pacific)).toBe("2026-12-18");
  });

  it("Formats_dates_and_times_on_the_store_s_clock", () => {
    expect(formatStoreDateTime("2026-12-18T13:00:00Z", eastern)).toBe("18 Dec 2026, 8:00 AM");
    expect(formatStoreDateTime("2026-12-18T13:00:00Z", pacific)).toBe("18 Dec 2026, 5:00 AM");
    expect(formatStoreTime("2026-12-18T05:05:00Z", eastern)).toBe("12:05 AM");
    expect(formatStoreTime("2026-12-18T17:30:00Z", eastern)).toBe("12:30 PM");
    expect(formatStoreTime("2026-12-19T02:00:00Z", eastern)).toBe("9:00 PM");
    expect(formatStoreDate("2026-12-19T03:30:00Z", eastern)).toBe("18 Dec 2026");
    expect(formatStoreTime("not a date", eastern)).toBe("");
    expect(formatStoreDateTime("not a date", eastern)).toBe("");
    expect(formatDay("2026-12-18")).toBe("18 Dec 2026");
    expect(formatDay("2027-03-01")).toBe("1 Mar 2027");
    expect(formatDay("18 Dec")).toBe("");
  });

  it("A_store_day_is_its_midnight_to_midnight_in_UTC_including_daylight_saving_days", () => {
    expect(storeDayRange("2026-12-18", eastern)).toEqual({ from: "2026-12-18T05:00:00.000Z", to: "2026-12-19T05:00:00.000Z" });
    // 14 Mar 2027: clocks go forward, a 23-hour day.
    expect(storeDayRange("2027-03-14", eastern)).toEqual({ from: "2027-03-14T05:00:00.000Z", to: "2027-03-15T04:00:00.000Z" });
    // 7 Nov 2027: clocks go back, a 25-hour day.
    expect(storeDayRange("2027-11-07", eastern)).toEqual({ from: "2027-11-07T04:00:00.000Z", to: "2027-11-08T05:00:00.000Z" });
    expect(storeDayRange("2026-12-31", pacific)).toEqual({ from: "2026-12-31T08:00:00.000Z", to: "2027-01-01T08:00:00.000Z" });
  });

  it("Names_zones_as_people_say_them", () => {
    expect(zoneName(eastern)).toBe("Eastern Time");
    expect(zoneName(pacific)).toBe("Pacific Time");
    // The tests run in Eastern Time (vite.config.ts): "" is the viewer's own zone.
    expect(zoneName("")).toBe("Eastern Time");
    expect(isKnownZone(eastern)).toBe(true);
    expect(isKnownZone("")).toBe(false);
    expect(isKnownZone("Mars/Olympus_Mons")).toBe(false);
  });

  it("Says_how_long_someone_has_waited", () => {
    const now = new Date("2026-12-18T15:00:00Z");
    expect(waitedFor("2026-12-18T14:59:30Z", now)).toBe("Waiting less than a minute");
    expect(waitedFor("2026-12-18T15:02:00Z", now)).toBe("Waiting less than a minute");
    expect(waitedFor("2026-12-18T14:59:00Z", now)).toBe("Waiting 1 minute");
    expect(waitedFor("2026-12-18T14:55:00Z", now)).toBe("Waiting 5 minutes");
    expect(waitedFor("2026-12-18T14:00:01Z", now)).toBe("Waiting 59 minutes");
    expect(waitedFor("2026-12-18T14:00:00Z", now)).toBe("Waiting 1 hour");
    expect(waitedFor("2026-12-18T13:00:00Z", now)).toBe("Waiting 2 hours");
    expect(waitedFor("2026-12-17T15:00:01Z", now)).toBe("Waiting 23 hours");
    expect(waitedFor("2026-12-17T15:00:00Z", now)).toBe("Waiting 1 day");
    expect(waitedFor("2026-12-15T12:00:00Z", now)).toBe("Waiting 3 days");
    expect(waitedFor("nonsense", now)).toBe("");
  });
});
