import { describe, expect, it } from "vitest";
import { sinceEarlierDay, stayedFrom, timeInStore, whenArrived } from "./showroomTime";

const eastern = "America/New_York";
const pacific = "America/Los_Angeles";

describe("showroomTime", () => {
  it.each([
    [-300_000, "less than a minute"],
    [0, "less than a minute"],
    [59_999, "less than a minute"],
    [60_000, "1 minute"],
    [35 * 60_000, "35 minutes"],
    [60 * 60_000, "1 hour"],
    [61 * 60_000, "1 hour 1 minute"],
    [125 * 60_000, "2 hours 5 minutes"],
    [26 * 3_600_000, "26 hours"],
  ])("Time_in_store_%i_ms", (ms, words) => {
    const from = "2026-12-18T15:00:00.000Z";
    expect(timeInStore(from, new Date(Date.parse(from) + ms).toISOString())).toBe(words);
  });

  it("Time_in_store_is_real_time_when_the_clocks_change", () => {
    // 8 Mar 2026: 1:50 AM to 3:10 AM with an hour skipped.
    expect(timeInStore("2026-03-08T06:50:00Z", "2026-03-08T07:10:00Z")).toBe("20 minutes");
    expect(stayedFrom("2026-03-08T06:50:00Z", "2026-03-08T07:10:00Z", eastern)).toBe("1:50 AM to 3:10 AM");
    // 1 Nov 2026: 1:30 AM to the second 1:10 AM.
    expect(timeInStore("2026-11-01T05:30:00Z", "2026-11-01T06:10:00Z")).toBe("40 minutes");
    expect(stayedFrom("2026-11-01T05:30:00Z", "2026-11-01T06:10:00Z", eastern)).toBe("1:30 AM to 1:10 AM");
  });

  it("Not_a_date_is_said_as_nothing", () => {
    expect(timeInStore("soon", "2026-12-18T15:00:00Z")).toBe("");
  });

  it.each([
    ["the same day", "2026-12-18T05:00:00Z", "2026-12-19T04:59:00Z", eastern, undefined],
    ["the day before, twenty minutes ago", "2026-12-18T04:50:00Z", "2026-12-18T05:10:00Z", eastern, "since yesterday"],
    ["two days before", "2026-12-16T20:00:00Z", "2026-12-18T15:00:00Z", eastern, "since 16 Dec 2026"],
    ["a month end", "2026-11-30T20:00:00Z", "2026-12-01T15:00:00Z", eastern, "since yesterday"],
    ["a year end", "2026-12-31T20:00:00Z", "2027-01-01T15:00:00Z", eastern, "since yesterday"],
    // 23 and 25 hours: "yesterday" is a calendar day, not 24 hours.
    ["before the short day ends", "2026-03-08T05:30:00Z", "2026-03-09T04:10:00Z", eastern, "since yesterday"],
    ["the start of the long day, 24.5 hours on", "2026-11-01T04:10:00Z", "2026-11-02T04:40:00Z", eastern, undefined],
    ["the day after the long day", "2026-11-01T04:10:00Z", "2026-11-02T05:10:00Z", eastern, "since yesterday"],
    // The same instants, another store's clock.
    ["already the next day in the East", "2026-12-19T04:50:00Z", "2026-12-19T06:00:00Z", eastern, "since yesterday"],
    ["still the same day in the West", "2026-12-19T04:50:00Z", "2026-12-19T06:00:00Z", pacific, undefined],
    ["a computer whose clock is behind", "2026-12-19T06:00:00Z", "2026-12-19T04:50:00Z", eastern, undefined],
  ])("Since_an_earlier_day_%s", (_case, arrived, now, zone, words) => {
    expect(sinceEarlierDay(arrived, new Date(now), zone)).toBe(words);
  });

  it("An_arrival_carries_its_date_only_from_an_earlier_day", () => {
    expect(whenArrived("2026-12-18T19:10:00Z", new Date("2026-12-18T20:00:00Z"), eastern)).toBe("2:10 PM");
    expect(whenArrived("2026-12-17T19:10:00Z", new Date("2026-12-18T20:00:00Z"), eastern)).toBe("17 Dec 2026, 2:10 PM");
  });

  it("A_stay_carries_the_second_date_only_when_it_ended_on_another_day", () => {
    expect(stayedFrom("2026-12-18T18:05:00Z", "2026-12-18T18:50:00Z", eastern)).toBe("1:05 PM to 1:50 PM");
    expect(stayedFrom("2026-12-18T04:50:00Z", "2026-12-18T05:10:00Z", eastern)).toBe("11:50 PM to 18 Dec 2026, 12:10 AM");
  });
});
