import { describe, expect, it } from "vitest";
import { channelIncluded, channelIncludedAnywhere } from "./contract";

// The dealer area's contract periods have no id or state (AdminEntitlementView): the shared rule reads only what it needs.
const period = (key: string, value: string, rooftopId: string | null, effectiveFrom = "2026-01-01T00:00:00Z", effectiveTo: string | null = null) => ({
  key,
  value,
  rooftopId,
  effectiveFrom,
  effectiveTo,
});
const now = new Date("2026-12-10T15:00:00Z");
const north = "00000000-0000-4000-8000-0000000000a1";
const south = "00000000-0000-4000-8000-0000000000a2";

describe("contract", () => {
  it("reads the store's own period, then the group's, then the default (not included)", () => {
    expect(channelIncluded("Sms", [], null, now)).toBe(false);
    expect(channelIncluded("Sms", [period("sms.included", "true", null)], north, now)).toBe(true);
    expect(channelIncluded("Sms", [period("sms.included", "true", null), period("sms.included", "false", north)], north, now)).toBe(false);
    expect(channelIncluded("Email", [period("sms.included", "true", null)], null, now)).toBe(false);
  });

  it("counts only periods in effect at now", () => {
    expect(channelIncluded("Sms", [period("sms.included", "true", null, "2027-01-01T00:00:00Z")], null, now)).toBe(false);
    expect(channelIncluded("Sms", [period("sms.included", "true", null, "2026-01-01T00:00:00Z", "2026-12-01T00:00:00Z")], null, now)).toBe(false);
  });

  it("is included anywhere when the group or any store includes it", () => {
    expect(channelIncludedAnywhere("Sms", [period("sms.included", "true", south)], [north, south], now)).toBe(true);
    expect(channelIncludedAnywhere("Sms", [period("sms.included", "true", south)], [north], now)).toBe(false);
  });
});
