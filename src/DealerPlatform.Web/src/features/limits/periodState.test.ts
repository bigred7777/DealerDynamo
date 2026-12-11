import { describe, expect, it } from "vitest";
import { buildLimitTables, periodState, scheduledChanges, scheduledChangeText, usageFigures, type EntitlementPeriod } from "./limitRows";

// The dealer area's use of the staff limits model (Plan 7 Task 5): periods without a state get one from the clock, by the server's rule.

const now = new Date("2026-12-10T15:00:00Z");
const store = { id: "00000000-0000-4000-8000-0000000000a1", name: "Example A Store" };
const period = (overrides: Partial<EntitlementPeriod>): EntitlementPeriod => ({
  key: "sms.monthlyAllowance",
  value: "10000",
  rooftopId: null,
  effectiveFrom: "2026-01-01T00:00:00Z",
  effectiveTo: null,
  ...overrides,
});

describe("periodState", () => {
  it("is future before the start, past from the end, else current (the server's rule)", () => {
    expect(periodState(period({}), now)).toBe("current");
    expect(periodState(period({ effectiveFrom: now.toISOString() }), now)).toBe("current");
    expect(periodState(period({ effectiveFrom: "2026-12-10T15:00:00.001Z" }), now)).toBe("future");
    expect(periodState(period({ effectiveTo: now.toISOString() }), now)).toBe("past");
    expect(periodState(period({ effectiveTo: "2026-12-10T15:00:00.001Z" }), now)).toBe("current");
  });
});

describe("the staff model with periods in the dealer area's shape", () => {
  const withState = (list: EntitlementPeriod[]) => list.map((p) => ({ ...p, state: periodState(p, now) }));
  const list = withState([
    period({ effectiveTo: "2027-01-01T00:00:00Z" }),
    period({ value: "15000", effectiveFrom: "2027-01-01T00:00:00Z" }),
    period({ value: "500", rooftopId: store.id }),
    // A cancelled scheduled change: no row, not scheduled.
    period({ key: "email.monthlyAllowance", value: "9", effectiveFrom: "2027-02-01T00:00:00Z", effectiveTo: "2027-02-01T00:00:00Z" }),
  ]);

  it("builds the rows in effect, with store rows named by store", () => {
    const tables = buildLimitTables(list, [store], []);
    const allowance = tables.texting.filter((r) => r.key === "sms.monthlyAllowance");
    expect(allowance.map((r) => [r.appliesTo, r.value])).toEqual([
      ["Whole group", "10000"],
      ["Example A Store", "500"],
    ]);
    expect(tables.email.find((r) => r.key === "email.monthlyAllowance")?.period).toBeUndefined();
  });

  it("lists the scheduled changes in words", () => {
    expect(scheduledChanges(list).map((p) => scheduledChangeText(p, [store]))).toEqual([
      "Monthly text allowance changes to 15,000 texts for the whole group on 1 Jan 2027.",
    ]);
  });
});

describe("usageFigures", () => {
  it("measures against an allowance only when there is one, rounding the percentage down", () => {
    expect(usageFigures({ units: 8214, allowance: 10000, unlimited: false })).toEqual({ units: 8214, allowance: 10000, percent: 82 });
    expect(usageFigures({ units: 799, allowance: 1000, unlimited: false })).toEqual({ units: 799, allowance: 1000, percent: 79 });
    expect(usageFigures({ units: 12, allowance: null, unlimited: true })).toEqual({ units: 12, allowance: null, percent: undefined });
    // Unreadable terms (no allowance, not unlimited) and nonsense counts.
    expect(usageFigures({ units: -3, allowance: null, unlimited: false })).toEqual({ units: 0, allowance: null, percent: undefined });
    expect(usageFigures({ units: 5, allowance: 0, unlimited: false })).toEqual({ units: 5, allowance: null, percent: undefined });
  });
});
