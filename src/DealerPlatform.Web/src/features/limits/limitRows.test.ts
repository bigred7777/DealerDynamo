import { describe, expect, it } from "vitest";
import { entitlement, fakeEntitlementId, usage } from "../../test/fixtures/limits";
import { limitCatalog } from "./limitCatalog";
import { limitChangeSchema, normalizeCount } from "./limitChangeSchema";
import {
  buildLimitTables,
  cancelOutcome,
  changeSummary,
  describeChange,
  formatMonth,
  formatValue,
  planChange,
  scheduledChanges,
  usageWarnings,
  valueAt,
  type RooftopUsage,
} from "./limitRows";

const storeA = { id: "00000000-0000-4000-8000-0000000000a1", name: "Example A Store" };
const storeB = { id: "00000000-0000-4000-8000-0000000000b1", name: "Example B Store" };

describe("planChange", () => {
  const key = "sms.monthlyAllowance";
  const current = entitlement({ id: fakeEntitlementId(1), key, value: "1000", effectiveTo: "2027-01-01T00:00:00Z" });
  const renewal = entitlement({ id: fakeEntitlementId(2), key, value: "2000", effectiveFrom: "2027-01-01T00:00:00Z", state: "future" });
  const cancelled = entitlement({ id: fakeEntitlementId(3), key, value: "9", effectiveFrom: "2027-03-01T00:00:00Z", effectiveTo: "2027-03-01T00:00:00Z" });
  const rows = [current, renewal, cancelled];

  it("replaces the period that covers the start", () => {
    expect(planChange(rows, key, null, "2026-12-10T15:00:00.000Z")).toEqual({ kind: "replace", period: current });
    expect(planChange(rows, key, null, "2027-02-01T00:00:00Z")).toEqual({ kind: "replace", period: renewal });
  });

  it("grants where nothing covers the start, ending where the next period at that level starts", () => {
    expect(planChange(rows, key, null, "2026-10-01T00:00:00Z")).toEqual({ kind: "grant", effectiveTo: current.effectiveFrom });
    expect(planChange(rows, key, storeA.id, "2026-12-10T15:00:00Z")).toEqual({ kind: "grant", effectiveTo: null });
  });

  it("refuses a start where a period already starts, and ignores cancelled periods", () => {
    expect(planChange(rows, key, null, "2027-01-01T00:00:00Z")).toEqual({ kind: "startsThen", period: renewal });
    expect(planChange(rows, key, null, "2027-03-01T00:00:00Z")).toEqual({ kind: "replace", period: renewal });
  });
});

describe("buildLimitTables and usage", () => {
  const rows = [
    entitlement({ id: fakeEntitlementId(10), key: "sms.monthlyAllowance", value: "1000" }),
    entitlement({ id: fakeEntitlementId(11), key: "sms.monthlyAllowance", value: "500", rooftopId: storeB.id }),
    entitlement({ id: fakeEntitlementId(12), key: "made.up", value: "x" }),
  ];
  const lines = (a: number, b: number, unattached = 0, options: Parameters<typeof usage>[3] = {}): RooftopUsage[] => [
    { rooftopId: null, usage: [usage("Sms", unattached, 1000, options)] },
    { rooftopId: storeA.id, usage: [usage("Sms", a, 1000, options)] },
    { rooftopId: storeB.id, usage: [usage("Sms", b, 500, options)] },
  ];

  it("gives every known key a row, store overrides their own rows, and unknown keys go under Other", () => {
    const tables = buildLimitTables(rows, [storeA, storeB], []);
    expect(tables.texting.filter((r) => r.key === "sms.monthlyAllowance").map((r) => r.appliesTo)).toEqual(["Whole group", "Example B Store"]);
    expect(tables.texting.find((r) => r.key === "sms.included")?.period).toBeUndefined();
    expect(tables.other.map((r) => [r.key, r.value])).toEqual([["made.up", "x"]]);
    const keys = [...tables.texting, ...tables.email, ...tables.allowance].map((r) => r.key);
    expect(new Set(keys)).toEqual(new Set(Object.keys(limitCatalog)));
  });

  it("rounds percentages down and warns from 80% and at 100%; the group row carries the stores it governs", () => {
    const tables = buildLimitTables(rows, [storeA, storeB], lines(799, 500, 5));
    const group = tables.texting.find((r) => r.key === "sms.monthlyAllowance" && r.rooftopId === null);
    expect(group?.usage.map((l) => [l.label, l.percent, l.level])).toEqual([
      ["Example A Store", 79, "ok"],
      ["Not tied to a store", 0, "ok"],
    ]);
    const store = tables.texting.find((r) => r.rooftopId === storeB.id);
    expect(store?.usage.map((l) => [l.percent, l.level])).toEqual([[100, "bad"]]);
    expect(usageWarnings(tables).map((w) => w.line.label)).toEqual(["Example B Store"]);
    const at80 = buildLimitTables(rows, [storeA, storeB], lines(800, 0));
    expect(usageWarnings(at80).map((w) => [w.line.label, w.line.level, w.row.rooftopId])).toEqual([["Example A Store", "warn", null]]);
  });

  it("never divides by zero: no limit and dealer-owned lines never warn", () => {
    const unlimited: RooftopUsage[] = [
      { rooftopId: storeA.id, usage: [usage("Sms", 50, 0)] },
      { rooftopId: storeB.id, usage: [usage("Sms", 70, null)] },
    ];
    const tables = buildLimitTables(rows, [storeA, storeB], unlimited);
    const all = [...tables.texting].flatMap((r) => r.usage);
    expect(all.map((l) => [l.percent, l.allowance, l.level])).toEqual([
      [undefined, null, "ok"],
      [undefined, null, "ok"],
    ]);
    const owned = buildLimitTables(rows, [storeA, storeB], lines(990, 600, 0, { blocksAtAllowance: false }));
    expect(usageWarnings(owned)).toEqual([]);
    expect(owned.texting.flatMap((r) => r.usage).every((l) => l.dealerOwned)).toBe(true);
  });

  it("lists future periods soonest first, skipping cancelled ones", () => {
    const later = entitlement({ id: fakeEntitlementId(20), key: "sms.included", value: "true", effectiveFrom: "2027-02-01T00:00:00Z", state: "future" });
    const sooner = entitlement({ id: fakeEntitlementId(21), key: "email.included", value: "true", effectiveFrom: "2027-01-01T00:00:00Z", state: "future" });
    const cancelled = { ...sooner, id: fakeEntitlementId(22), effectiveTo: sooner.effectiveFrom };
    expect(scheduledChanges([later, cancelled, sooner]).map((e) => e.id)).toEqual([sooner.id, later.id]);
  });
});

describe("words", () => {
  it("formats values and months", () => {
    expect(formatValue(limitCatalog["sms.monthlyAllowance"], "10000")).toBe("10,000 texts");
    expect(formatValue(limitCatalog["sms.monthlyAllowance"], "0")).toBe("No limit");
    expect(formatValue(limitCatalog["sms.numbersPerRooftop"], "1200")).toBe("1,200");
    expect(formatValue(limitCatalog["sms.dealerOwnedAccount"], "true")).toBe("Dealer's own account");
    expect(formatValue(limitCatalog["sms.included"], "false")).toBe("No");
    expect(formatValue(undefined, "raw")).toBe("raw");
    expect(formatMonth("2026-12-01")).toBe("December 2026");
  });

  it("reads counts as typed and checks them against the server's range", () => {
    expect(normalizeCount("12,000")).toBe("12000");
    expect(normalizeCount(" 7 ")).toBe("7");
    expect(normalizeCount("012")).toBeUndefined();
    expect(normalizeCount("0")).toBe("0");
    expect(normalizeCount("012,000")).toBeUndefined();
    expect(normalizeCount("12.5")).toBeUndefined();
    expect(normalizeCount("-1")).toBeUndefined();
    expect(normalizeCount("12,50")).toBeUndefined();
    expect(normalizeCount("1,2345")).toBeUndefined();
    expect(normalizeCount("1 000")).toBeUndefined();
    expect(normalizeCount("1,234,567")).toBe("1234567");
    const schema = limitChangeSchema({ kind: "count", today: () => new Date(2026, 11, 10) });
    const base = { appliesTo: "", starts: "today" as const, startDate: "", contractRef: "MSA-1", reason: "Why" };
    expect(schema.safeParse({ ...base, value: "2147483647" }).success).toBe(true);
    expect(schema.safeParse({ ...base, value: "2147483648" }).success).toBe(false);
    expect(schema.safeParse({ ...base, value: "1", starts: "later", startDate: "2026-12-11" }).success).toBe(false);
    expect(schema.safeParse({ ...base, value: "1", starts: "later", startDate: "2026-12-12" }).success).toBe(true);
    expect(schema.safeParse({ ...base, value: "1", contractRef: "x".repeat(101) }).success).toBe(false);
  });
});

describe("what a change or a cancel does", () => {
  const key = "sms.monthlyAllowance";
  const current = entitlement({ id: fakeEntitlementId(30), key, value: "1000", effectiveTo: "2027-01-01T00:00:00Z", state: "current" });
  const renewal = entitlement({ id: fakeEntitlementId(31), key, value: "2000", effectiveFrom: "2027-01-01T00:00:00Z", state: "future" });
  const store = entitlement({ id: fakeEntitlementId(32), key, value: "300", rooftopId: storeA.id });
  const rows = [current, renewal, store];

  it("resolves the value at a level and instant as the server does", () => {
    expect(valueAt(rows, key, null, "2026-12-10T00:00:00Z")).toBe("1000");
    expect(valueAt(rows, key, null, "2027-01-01T00:00:00Z")).toBe("2000");
    expect(valueAt(rows, key, storeA.id, "2027-01-01T00:00:00Z")).toBe("300");
    expect(valueAt(rows, key, storeB.id, "2026-12-10T00:00:00Z")).toBe("1000");
    expect(valueAt([], key, null, "2026-12-10T00:00:00Z")).toBe("0");
  });

  it("says what a cancel leaves in place", () => {
    expect(cancelOutcome(rows, renewal, [storeA])).toBe("The current value of 1,000 texts for the whole group will continue after 1 Jan 2027.");
    expect(cancelOutcome([renewal], renewal, [storeA])).toBe("From 1 Jan 2027 the whole group stays on the default (No limit).");
    const storeLater = { ...renewal, id: fakeEntitlementId(33), rooftopId: storeA.id };
    expect(cancelOutcome([storeLater, current], storeLater, [storeA])).toBe(
      "From 1 Jan 2027 Example A Store stays on the whole group's value (No limit).",
    );
    expect(cancelOutcome([storeLater, current, renewal], storeLater, [storeA])).toBe(
      "From 1 Jan 2027 Example A Store stays on the whole group's value (2,000 texts).",
    );
    const ending = { ...renewal, effectiveTo: "2027-03-01T00:00:00Z" };
    expect(cancelOutcome([current, ending], ending, [storeA])).toBe(
      "The current value of 1,000 texts for the whole group will continue after 1 Jan 2027, until 1 Mar 2027.",
    );
  });

  it("summarises a change, its end and a zero allowance", () => {
    const definition = limitCatalog[key];
    if (definition === undefined) throw new Error("catalog");
    const base = { entitlements: rows, key, definition, dealerName: "Example Motors", stores: [storeA], rooftopId: null, startsToday: true };
    expect(changeSummary({ ...base, value: "1500", start: "2026-12-10T15:00:00Z" })).toBe(
      "Changes the monthly text allowance for Example Motors (whole group) from 1,000 texts to 1,500 texts, starting today, until 1 Jan 2027, when the scheduled change to 2,000 texts starts.",
    );
    expect(changeSummary({ ...base, value: "0", start: "2027-02-01T00:00:00Z", startsToday: false })).toBe(
      "Changes the monthly text allowance for Example Motors (whole group) from 2,000 texts to No limit, starting 1 Feb 2027. 0 removes the limit: texts will never stop at an allowance.",
    );
    expect(changeSummary({ ...base, value: undefined, start: "2026-12-10T15:00:00Z" })).toBeUndefined();
    expect(changeSummary({ ...base, value: "5", start: "2027-01-01T00:00:00Z", startsToday: false })).toMatch(/already starts on 1 Jan 2027/);
    expect(describeChange({ ...base, value: "1000", start: "2026-12-10T15:00:00Z" })).toMatchObject({
      text: "This is the same as the current value for Example Motors (whole group): 1,000 texts. Nothing would change.",
      sendable: false,
    });
  });
});
