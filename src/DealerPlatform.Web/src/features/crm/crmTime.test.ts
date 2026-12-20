import { describe, expect, it } from "vitest";
import {
  formatDay,
  formatDayLong,
  formatStoreDate,
  formatStoreDateTime,
  formatStoreTime,
  formatTimeOfDay,
  isKnownZone,
  storeDayAndTime,
  storeDayRange,
  storeInstant,
  storeToday,
  waitedFor,
  zoneName,
} from "./crmTime";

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
  it("Formats_a_calendar_day_with_its_weekday", () => {
    expect(formatDayLong("2026-12-18")).toBe("Friday, 18 Dec 2026");
    expect(formatDayLong("2026-03-08")).toBe("Sunday, 8 Mar 2026");
    expect(formatDayLong("2027-01-04")).toBe("Monday, 4 Jan 2027");
    expect(formatDayLong("")).toBe("");
    expect(formatDayLong("2026-12-1")).toBe("");
    expect(formatDayLong("2026-02-30")).toBe("");
  });

  it("Formats_a_time_of_day", () => {
    expect(formatTimeOfDay("08:00")).toBe("8:00 AM");
    expect(formatTimeOfDay("00:05")).toBe("12:05 AM");
    expect(formatTimeOfDay("12:30")).toBe("12:30 PM");
    expect(formatTimeOfDay("23:55")).toBe("11:55 PM");
    expect(formatTimeOfDay("08:00:30")).toBe("8:00 AM");
    expect(formatTimeOfDay("")).toBe("");
    expect(formatTimeOfDay("24:00")).toBe("");
    expect(formatTimeOfDay("8:00")).toBe("");
  });

  it("A_store_day_and_time_is_an_instant_whatever_the_viewer_s_zone", () => {
    expect(storeInstant("2026-12-18", "08:00", eastern)).toBe("2026-12-18T13:00:00.000Z");
    // Task 12's brief named this localToInstant: a task due 5:00 PM Eastern.
    expect(storeInstant("2026-12-18", "17:00", "America/New_York")).toBe("2026-12-18T22:00:00.000Z");
    expect(storeInstant("2026-12-18", "08:00", pacific)).toBe("2026-12-18T16:00:00.000Z");
    // Review Focus 4: 11:30 PM Eastern on 18 Dec is 04:30 UTC on 19 Dec.
    expect(storeInstant("2026-12-18", "23:30", eastern)).toBe("2026-12-19T04:30:00.000Z");
    expect(storeInstant("2026-07-01", "09:15", eastern)).toBe("2026-07-01T13:15:00.000Z");
    expect(storeInstant("", "08:00", eastern)).toBe("");
    expect(storeInstant("2026-12-18", "", eastern)).toBe("");
    expect(storeInstant("2026-02-30", "08:00", eastern)).toBe("");
  });

  it("A_time_skipped_by_the_spring_change_moves_forward_by_the_gap", () => {
    // 8 Mar 2026: Eastern clocks go from 2:00 AM straight to 3:00 AM (07:00 UTC).
    expect(storeInstant("2026-03-08", "01:59", eastern)).toBe("2026-03-08T06:59:00.000Z");
    expect(storeInstant("2026-03-08", "02:30", eastern)).toBe("2026-03-08T07:30:00.000Z");
    expect(storeDayAndTime("2026-03-08T07:30:00.000Z", eastern)).toEqual({ day: "2026-03-08", time: "03:30" });
    expect(storeInstant("2026-03-08", "03:00", eastern)).toBe("2026-03-08T07:00:00.000Z");
  });

  it("A_time_repeated_by_the_autumn_change_is_the_first_of_the_two", () => {
    // 1 Nov 2026: Eastern clocks go from 2:00 AM back to 1:00 AM (06:00 UTC); 1:30 AM happens twice.
    expect(storeInstant("2026-11-01", "01:30", eastern)).toBe("2026-11-01T05:30:00.000Z");
    expect(storeInstant("2026-11-01", "00:30", eastern)).toBe("2026-11-01T04:30:00.000Z");
    expect(storeInstant("2026-11-01", "02:30", eastern)).toBe("2026-11-01T07:30:00.000Z");
  });

  it("An_instant_reads_back_as_the_store_s_day_and_time", () => {
    // Review Focus 4: 03:30 UTC on 19 Dec is still 18 Dec in Eastern Time.
    expect(storeDayAndTime("2026-12-19T03:30:00Z", eastern)).toEqual({ day: "2026-12-18", time: "22:30" });
    expect(storeDayAndTime("2026-12-19T03:30:00Z", pacific)).toEqual({ day: "2026-12-18", time: "19:30" });
    expect(storeDayAndTime("2026-11-01T05:30:00Z", eastern)).toEqual({ day: "2026-11-01", time: "01:30" });
    expect(storeDayAndTime("2026-11-01T06:30:00Z", eastern)).toEqual({ day: "2026-11-01", time: "01:30" });
    expect(storeDayAndTime("not a date", eastern)).toBeUndefined();
    for (const [day, time] of [
      ["2026-12-18", "08:00"],
      ["2026-12-18", "23:55"],
      ["2026-03-08", "03:00"],
      ["2026-11-01", "00:00"],
    ] as const) {
      expect(storeDayAndTime(storeInstant(day, time, pacific), pacific)).toEqual({ day, time });
    }
  });

  it("The_2027_change_days_go_forward_by_the_gap_and_take_the_first_of_a_repeated_time", () => {
    expect(storeInstant("2027-03-14", "02:30", eastern)).toBe("2027-03-14T07:30:00.000Z");
    expect(storeInstant("2027-03-14", "03:00", eastern)).toBe("2027-03-14T07:00:00.000Z");
    expect(storeInstant("2027-11-07", "01:30", eastern)).toBe("2027-11-07T05:30:00.000Z");
    expect(storeInstant("2027-11-07", "02:00", eastern)).toBe("2027-11-07T07:00:00.000Z");
    expect(storeInstant("2027-03-14", "02:30", pacific)).toBe("2027-03-14T10:30:00.000Z");
    expect(storeInstant("2027-11-07", "01:30", pacific)).toBe("2027-11-07T08:30:00.000Z");
  });

  it("A_zone_with_a_half_hour_offset_and_one_without_daylight_time", () => {
    // Asia/Kolkata is 5:30 ahead all year: 00:15 on 18 Dec there is 18:45 UTC the day before, and reads back the same.
    expect(storeInstant("2026-12-18", "00:15", "Asia/Kolkata")).toBe("2026-12-17T18:45:00.000Z");
    expect(storeDayAndTime("2026-12-17T18:45:00.000Z", "Asia/Kolkata")).toEqual({ day: "2026-12-18", time: "00:15" });
    // America/Phoenix keeps 7 behind through the change days the rest of the country has.
    expect(storeInstant("2026-03-08", "02:30", "America/Phoenix")).toBe("2026-03-08T09:30:00.000Z");
    expect(storeInstant("2026-11-01", "01:30", "America/Phoenix")).toBe("2026-11-01T08:30:00.000Z");
    expect(storeDayAndTime("2026-07-01T16:00:00.000Z", "America/Phoenix")).toEqual({ day: "2026-07-01", time: "09:00" });
  });

  it("The_second_of_a_repeated_time_does_not_round_trip_so_an_unchanged_form_sends_the_original_instant", () => {
    // 06:30 UTC on 1 Nov 2026 is the second 1:30 AM in Eastern Time; the day and time read back give the first one.
    const second = "2026-11-01T06:30:00.000Z";
    const { day, time } = storeDayAndTime(second, eastern) ?? { day: "", time: "" };
    expect(storeInstant(day, time, eastern)).toBe("2026-11-01T05:30:00.000Z");
  });
});
