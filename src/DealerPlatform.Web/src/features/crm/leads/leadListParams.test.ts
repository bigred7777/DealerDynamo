import { describe, expect, it } from "vitest";
import {
  allowedFilters,
  anyFilter,
  arrivalFilters,
  dayRangeProblem,
  defaultLeadFilters,
  isNewAndMine,
  leadListQuery,
  presetFrom,
  samePagesOf,
  type LeadFilters,
} from "./leadListParams";

const store = "00000000-0000-4000-8000-0000000000C1";
const eastern = "America/New_York";
const filters = (overrides: Partial<LeadFilters> = {}): LeadFilters => ({ ...defaultLeadFilters, ...overrides });

describe("leadListParams", () => {
  it("My day's link reads as New and Me, page 1, no days", () => {
    expect(presetFrom("?status=New&assigned=me")).toEqual({ status: "New", assigned: "me", from: "", to: "", page: 1 });
  });

  it.each([
    ["?status=Working", { status: "Working", assigned: "" }],
    ["?assigned=me", { status: "", assigned: "me" }],
    ["?status=new&assigned=me", { status: "", assigned: "me" }],
    ["?status=Sold&assigned=me", { status: "", assigned: "me" }],
  ])("%s reads only the values it allows", (search, expected) => {
    expect(presetFrom(search)).toEqual({ ...defaultLeadFilters, ...expected });
  });

  it.each(["", "?", "?assigned=unassigned", "?assigned=00000000-0000-4000-8000-0000000000b2", "?page=3&from=2026-12-01", "?q=Sample"])(
    "%s is no preset at all",
    (search) => {
      expect(presetFrom(search)).toBeUndefined();
    },
  );

  it("The query sends the store, the filters by the server's names and the page size", () => {
    expect(leadListQuery(store, filters(), eastern)).toEqual({ rooftopId: store, page: 1, pageSize: 25 });
    expect(leadListQuery(store, filters({ status: "New", assigned: "me", page: 2 }), eastern)).toEqual({
      rooftopId: store,
      status: "New",
      assignedTo: "me",
      page: 2,
      pageSize: 25,
    });
    expect(leadListQuery(store, filters({ assigned: "unassigned" }), eastern)).toMatchObject({ assignedTo: "unassigned" });
  });

  it("Received days are the store's days, the last one up to its final millisecond", () => {
    expect(leadListQuery(store, filters({ from: "2026-12-18", to: "2026-12-18" }), eastern)).toMatchObject({
      receivedFrom: "2026-12-18T05:00:00.000Z",
      receivedTo: "2026-12-19T04:59:59.999Z",
    });
    expect(leadListQuery(store, filters({ from: "2026-12-18", to: "2026-12-18" }), "America/Los_Angeles")).toMatchObject({
      receivedFrom: "2026-12-18T08:00:00.000Z",
      receivedTo: "2026-12-19T07:59:59.999Z",
    });
    expect(leadListQuery(store, filters({ to: "2026-12-18" }), eastern)).not.toHaveProperty("receivedFrom");
  });

  it("A first day after the last is refused; one day, an open end or none is fine", () => {
    expect(dayRangeProblem("2026-12-19", "2026-12-18")).toBe("order");
    expect(dayRangeProblem("2026-12-18", "2026-12-18")).toBeUndefined();
    expect(dayRangeProblem("2026-12-18", "")).toBeUndefined();
    expect(dayRangeProblem("", "")).toBeUndefined();
  });

  it("Nobody is dropped without lead.assign; everything else stays", () => {
    expect(allowedFilters(filters({ assigned: "unassigned", status: "New", page: 3 }), false)).toEqual(filters({ status: "New", page: 3 }));
    expect(allowedFilters(filters({ assigned: "unassigned" }), true)).toEqual(filters({ assigned: "unassigned" }));
    expect(allowedFilters(filters({ assigned: "me" }), false)).toEqual(filters({ assigned: "me" }));
  });

  it("Arriving at another store than the kept one starts at page 1 with what it allows, and says when Nobody was dropped", () => {
    const other = "00000000-0000-4000-8000-0000000000C2";
    const kept = { storeId: store, filters: filters({ assigned: "unassigned", status: "New", page: 2 }) };
    expect(arrivalFilters(kept, store.toLowerCase(), true)).toEqual({ filters: kept.filters, dropped: false });
    expect(arrivalFilters(kept, other, false)).toEqual({ filters: filters({ status: "New", page: 1 }), dropped: true });
    expect(arrivalFilters(kept, other, true)).toEqual({ filters: filters({ assigned: "unassigned", status: "New", page: 1 }), dropped: false });
    expect(arrivalFilters({ storeId: undefined, filters: defaultLeadFilters }, other, false)).toEqual({ filters: defaultLeadFilters, dropped: false });
    // The same store keeps its page, less Nobody where it is no longer allowed (no note: nothing moved).
    expect(arrivalFilters(kept, store, false)).toEqual({ filters: filters({ status: "New", page: 2 }), dropped: false });
  });

  it("Knows when a filter is set and when the list is My day's", () => {
    expect(anyFilter(filters({ page: 4 }))).toBe(false);
    expect(anyFilter(filters({ to: "2026-12-18" }))).toBe(true);
    expect(isNewAndMine(filters({ status: "New", assigned: "me", page: 2 }))).toBe(true);
    expect(isNewAndMine(filters({ status: "New" }))).toBe(false);
  });

  it("Pages of the same filters are the same list; another filter is not", () => {
    expect(samePagesOf(filters({ status: "New", page: 1 }), filters({ status: "New", page: 2 }))).toBe(true);
    expect(samePagesOf(filters({ status: "New" }), filters({ status: "Working" }))).toBe(false);
    expect(samePagesOf(filters({ from: "2026-12-01" }), filters())).toBe(false);
  });
});
