import { describe, expect, it } from "vitest";
import { appointment } from "../../../test/fixtures/crm";
import { visitOf } from "../../../test/fixtures/crmShowroom";
import type { UpQueueEntry } from "../crmTypes";
import { afterShown, attemptOf, begunSince, concerns, doubtedBy, nextUp, openVisitOf, sameName, settledBy, todaysAppointment } from "./walkInRules";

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

  it("An_open_visit_is_found_by_the_customer_s_id_whatever_its_case", () => {
    const visit = visitOf(1, { customerId: "AB" });
    expect(openVisitOf({ visits: [visit], more: false }, "ab")).toBe(visit);
    expect(openVisitOf({ visits: [visit], more: false }, "cd")).toBeUndefined();
    expect(openVisitOf(undefined, "ab")).toBeUndefined();
  });

  it("Visits_begun_since_a_try_use_server_times_only", () => {
    const old = visitOf(1);
    const before = visitOf(2, { arrivedAt: "2026-12-18T14:40:00Z" });
    const attempt = attemptOf({ visits: [before], more: true }, { customerId: null, upType: "Fresh", salespersonId: null });
    const fresh = visitOf(3, { arrivedAt: "2026-12-18T14:50:00Z" });
    // An older one that only came back into the 200 is not new.
    expect(begunSince({ visits: [old, before, fresh], more: false }, attempt)).toEqual([fresh]);
    expect(begunSince({ visits: [{ ...fresh, upType: "BeBack" }], more: false }, attempt)).toEqual([]);
    const named = attemptOf({ visits: [], more: false }, { customerId: null, upType: "Fresh", salespersonId: "someone" });
    expect(begunSince({ visits: [fresh], more: false }, named)).toEqual([]);
    // A new one is new whatever its time says: two servers' clocks can differ.
    const earlier = visitOf(4, { arrivedAt: "2026-12-18T14:39:58Z" });
    const all = attemptOf({ visits: [before], more: false }, { customerId: null, upType: "Fresh", salespersonId: null });
    expect(begunSince({ visits: [earlier, before], more: false }, all)).toEqual([earlier]);
    // Cut off, only what is older than the oldest one listed may have been there.
    const cut = attemptOf({ visits: [before, fresh], more: true }, { customerId: null, upType: "Fresh", salespersonId: null });
    const between = visitOf(5, { arrivedAt: "2026-12-18T14:45:00Z" });
    expect(begunSince({ visits: [old, before, between, fresh], more: true }, cut)).toEqual([between]);
    // With no list before the try, any visit like it may be it.
    expect(begunSince({ visits: [old, fresh], more: false }, attemptOf(undefined, { customerId: null, upType: "Fresh", salespersonId: null }))).toEqual([old, fresh]);
  });

  it("A_try_whose_customer_was_shown_is_over_only_on_a_whole_list", () => {
    const visit = visitOf(1, { customerId: "AB", customerName: "Pat Sample" });
    const chosen = attemptOf({ visits: [], more: false }, { customerId: "ab", upType: "Fresh", salespersonId: null });
    const shown = new Set([visit.id.toLowerCase()]);
    expect(afterShown([chosen], { visits: [visit], more: true }, shown)).toEqual([chosen]);
    expect(afterShown([chosen], { visits: [], more: false }, shown)).toEqual([chosen]);
    expect(afterShown([chosen], undefined, shown)).toEqual([chosen]);
    expect(afterShown([chosen], { visits: [visit], more: false }, new Set(["another"]))).toEqual([chosen]);
    expect(afterShown([chosen], { visits: [visit], more: false }, shown)).toEqual([]);
    // A typed one stays for its own name only, also once that visit has ended.
    const typed = attemptOf({ visits: [], more: false }, { customerId: null, newCustomer: { firstName: "Pat", lastName: "Sample", phone: null, email: null }, upType: "Fresh", salespersonId: null });
    // Not when what was shown is somebody else's visit.
    expect(afterShown([typed], { visits: [visit], more: false }, new Set(["another"]))).toEqual([typed]);
    const [left] = afterShown([typed], { visits: [visit], more: false }, shown);
    if (left === undefined) throw new Error("The try went.");
    expect([concerns(typed, { name: "Alex" }), concerns(left, { name: "Alex" }), concerns(left, { name: "pat sample" })]).toEqual([true, false, true]);
    expect(doubtedBy({ visits: [visitOf(2)], more: false }, left)).toEqual([]);
  });

  it("A_try_whose_visit_was_shown_still_concerns_the_same_email_or_phone", () => {
    const visit = visitOf(1, { customerName: "Pat Sample" });
    const sent = { customerId: null, newCustomer: { firstName: "Pat", lastName: "Sample", phone: "(555) 010-0077", email: " Pat@Example.com " }, upType: "Fresh" as const, salespersonId: null };
    const [told] = afterShown([attemptOf({ visits: [], more: false }, sent)], { visits: [visit], more: false }, new Set([visit.id.toLowerCase()]));
    if (told === undefined) throw new Error("The try went.");
    const about = (email: string, phone: string) => concerns(told, { name: "Patricia Sample", email, phone });
    expect([about("pat@example.com", ""), about("", "+1 555 010 0077"), about("other@example.com", "(555) 010-0078"), about("", "")]).toEqual([true, true, false, false]);
    // Nothing typed is not the same as nothing typed.
    const [bare] = afterShown([attemptOf({ visits: [], more: false }, { ...sent, newCustomer: { ...sent.newCustomer, phone: null, email: null } })], { visits: [visit], more: false }, new Set([visit.id.toLowerCase()]));
    expect(bare !== undefined && concerns(bare, { name: "Alex", email: "", phone: "" })).toBe(false);
  });

  it("The_visits_doubted_when_the_dialog_closed_are_a_try_s_only_candidates", () => {
    const [jordan, later] = [visitOf(1), visitOf(2)];
    const typed = attemptOf({ visits: [], more: false }, { customerId: null, newCustomer: { firstName: "J", lastName: null, phone: null, email: null }, upType: "Fresh", salespersonId: null });
    const shown = new Set([jordan.id.toLowerCase()]);
    const after = (open: Parameters<typeof afterShown>[1]) => doubtedBy({ visits: [jordan, later], more: false }, afterShown([typed], open, shown)[0] ?? typed);
    expect(after({ visits: [jordan], more: false })).toEqual([jordan]);
    // One that was not on screen yet, or a list cut off, may still hold the try's own.
    expect(after({ visits: [jordan, later], more: false })).toEqual([jordan, later]);
    expect(after({ visits: [jordan], more: true })).toEqual([jordan, later]);
  });

  it("A_visit_told_apart_is_known_to_the_other_tries_but_not_to_its_own_name_s", () => {
    const pat = visitOf(1, { customerName: "Pat Sample" });
    const other = visitOf(2);
    const open = { visits: [pat, other], more: false };
    const typed = (firstName: string, lastName: string) => attemptOf({ visits: [], more: false }, { customerId: null, newCustomer: { firstName, lastName, phone: null, email: null }, upType: "Fresh", salespersonId: null });
    const saved = { visitId: "x", customerId: "y", name: "Patricia Sample", apart: [pat, other] };
    const left = settledBy([typed("Pat", "Sample"), typed("Alex", "Fictional")], saved);
    expect(left.map((attempt) => doubtedBy(open, attempt))).toEqual([[pat], []]);
    // Nor to the try for the customer it is of.
    const chosen = attemptOf({ visits: [], more: false }, { customerId: pat.customerId.toUpperCase(), upType: "Fresh", salespersonId: null });
    expect(settledBy([chosen], saved).map((attempt) => doubtedBy(open, attempt))).toEqual([[pat]]);
  });

  it("Names_are_the_same_whatever_the_case_and_spaces", () => {
    expect(sameName(" jordan  SAMPLE", "Jordan Sample")).toBe(true);
    expect(sameName("Jordan", "Jordan Sample")).toBe(false);
    expect(sameName("", "")).toBe(false);
  });
});
