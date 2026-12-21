import { describe, expect, it } from "vitest";
import { leadDetail } from "../../../test/crmWorkspace";
import type { LeadDetail } from "../crmTypes";
import { onlyStampMoved } from "./leadWrites";

/**
 * Final review B-I1, re-review m3: a lead write refused 412 is sent again once only when nothing but the first-response stamp and the
 * row version moved. Every other member, changed alone, must stop the resend (the banner shows instead).
 */
const seen = leadDetail({ status: "New", firstResponseAt: null });
const other = "00000000-0000-4000-8000-0000000000e1";

describe("onlyStampMoved", () => {
  it.each<{ what: string; change: Partial<LeadDetail> }>([
    { what: "store", change: { rooftopId: other } },
    { what: "status", change: { status: "Working" } },
    { what: "closed state", change: { status: "Lost" } },
    { what: "salesperson", change: { assignedUserId: other, assignedUserDisplayName: "Morgan Example" } },
    { what: "salesperson's name alone", change: { assignedUserDisplayName: "Name unavailable" } },
    { what: "BDC agent", change: { bdcUserId: other } },
    { what: "release", change: { releasedAt: "2026-12-18T14:00:00Z" } },
    { what: "duplicate of", change: { duplicateOfLeadId: other } },
    { what: "customer", change: { customerId: other } },
    { what: "customer's name", change: { customerDisplayName: "Casey Placeholder" } },
    { what: "source", change: { leadSourceId: other, leadSourceName: "Walk-in" } },
    { what: "type", change: { type: "Service" } },
    { what: "received", change: { receivedAt: "2026-12-18T12:00:00Z" } },
    { what: "vehicle of interest", change: { vehicleOfInterestId: other } },
    { what: "desired vehicle", change: { desiredYear: 2024, desiredMake: "Other", desiredModel: "Sedan" } },
    { what: "trade-in", change: { tradeInDescription: "None" } },
  ])("a change of $what alone (with the stamp and version) stops the resend", ({ change }) => {
    expect(onlyStampMoved(seen, { ...seen, ...change, firstResponseAt: "2026-12-18T15:00:05Z", rowVersion: "AAAAAAAAZZ9=" })).toBe(false);
  });

  it("only the first-response stamp and the version moved: resend", () => {
    expect(onlyStampMoved(seen, { ...seen, firstResponseAt: "2026-12-18T15:00:05Z", rowVersion: "AAAAAAAAZZ9=" })).toBe(true);
  });

  it("only the version moved: resend (nothing the person sees changed)", () => {
    expect(onlyStampMoved(seen, { ...seen, rowVersion: "AAAAAAAAZZ9=" })).toBe(true);
  });

  it("covers every member a lead has: each one but the stamp and the version is compared", () => {
    for (const member of Object.keys(seen) as (keyof LeadDetail)[]) {
      if (member === "firstResponseAt" || member === "rowVersion") continue;
      const changed = { ...seen, [member]: `${String(seen[member])}-changed` };
      expect(onlyStampMoved(seen, changed), member).toBe(false);
    }
  });
});
