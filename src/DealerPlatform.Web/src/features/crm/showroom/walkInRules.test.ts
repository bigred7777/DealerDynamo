import { describe, expect, it } from "vitest";
import { appointment } from "../../../test/fixtures/crm";
import { visitOf } from "../../../test/fixtures/crmShowroom";
import type { UpQueueEntry } from "../crmTypes";
import { nextUp, sameName, todaysAppointment, visitThatStops } from "./walkInRules";

const member = (userId: string, status: UpQueueEntry["status"], canTakeCustomers = true): UpQueueEntry => ({ userId, displayName: userId, position: 1, status, canTakeCustomers });

describe("walkInRules", () => {
  it("Next_up_skips_away_busy_and_ineligible", () => {
    expect(nextUp([member("a", "Away"), member("b", "WithCustomer"), member("c", "Available", false), member("d", "Available"), member("e", "Available")])?.userId).toBe("d");
    expect(nextUp([member("a", "Away")])).toBeUndefined();
  });

  it("Only_a_live_Sales_appointment_and_the_nearest_of_two", () => {
    const now = new Date("2026-12-18T15:00:00Z");
    const at = (n: number, hour: number, over = {}) => appointment(n, { scheduledStart: `2026-12-18T${String(hour)}:00:00Z`, ...over });
    expect(todaysAppointment([at(1, 14), at(2, 17)], now)?.id).toBe(at(1, 14).id);
    expect(todaysAppointment([at(1, 12), at(2, 17)], now)?.id).toBe(at(2, 17).id);
    for (const over of [{ type: "Service" }, { type: "Delivery" }, { status: "Cancelled" }, { status: "Showed" }, { status: "NoShow" }]) expect(todaysAppointment([at(1, 15, over)], now)).toBeUndefined();
    for (const status of ["Scheduled", "Confirmed"]) expect(todaysAppointment([at(1, 15, { status })], now)).toBeDefined();
  });

  it("Only_a_visit_surely_from_the_store_s_today_stops_a_walk_in", () => {
    const now = new Date("2026-12-18T04:30:00Z"); // 11:30 PM on the 17th in New York, 6:30 PM in Honolulu
    const at = (timeZone: string, ...arrivals: string[]) => visitThatStops({ visits: arrivals.map((arrivedAt, i) => visitOf(i + 1, { customerId: "AB", arrivedAt })), more: false }, "ab", timeZone, now)?.arrivedAt;
    const [morning, dayBefore] = ["2026-12-17T14:00:00Z", "2026-12-17T04:59:00Z"];
    expect(at("America/New_York", morning)).toBe(morning);
    expect(at("America/New_York", dayBefore)).toBeUndefined();
    expect(at("Pacific/Honolulu", dayBefore)).toBeUndefined();
    expect(at("Pacific/Honolulu", "2026-12-17T10:00:00Z")).toBe("2026-12-17T10:00:00Z");
    // The newest, as the server reports it.
    expect(at("America/New_York", dayBefore, morning, "2026-12-17T20:00:00Z")).toBe("2026-12-17T20:00:00Z");
    // No time zone: a visit of any day, as on the server. One this browser does not know: the server decides.
    expect(at("", dayBefore)).toBe(dayBefore);
    expect(at("Mars/Olympus", morning)).toBeUndefined();
    expect(visitThatStops({ visits: [visitOf(1)], more: false }, "ab", "", now)).toBeUndefined();
    expect(visitThatStops(undefined, "ab", "", now)).toBeUndefined();
  });

  it("Names_are_the_same_whatever_the_case_and_spaces", () => {
    expect(sameName(" jordan  SAMPLE", "Jordan Sample")).toBe(true);
    expect(sameName("Jordan", "Jordan Sample")).toBe(false);
    expect(sameName("", "")).toBe(false);
  });
});
