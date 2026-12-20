import { describe, expect, it } from "vitest";
import {
  appointmentListQuery,
  arrivalAppointmentFilters,
  defaultAppointmentFilters,
  presetFrom,
  samePagesOf,
  shiftDay,
  whoseShown,
  type AppointmentFilters,
} from "./appointmentListParams";

const store = "00000000-0000-4000-80d0-000000000001";
const other = "00000000-0000-4000-80d0-000000000002";
const me = "00000000-0000-4000-80b0-000000000001";
const filters = (overrides: Partial<AppointmentFilters> = {}): AppointmentFilters => ({ ...defaultAppointmentFilters, ...overrides });

describe("appointmentListParams", () => {
  it("My day's link reads as Mine on the store's today; nothing else is read from an address", () => {
    expect(presetFrom("?with=me")).toEqual(filters({ whose: "me" }));
    expect(presetFrom("?with=me&day=2026-12-21")).toEqual(filters({ whose: "me" }));
    expect(presetFrom("?with=" + me)).toBeUndefined();
    expect(presetFrom("?day=2026-12-21")).toBeUndefined();
    expect(presetFrom("")).toBeUndefined();
  });

  it("The day is the store's day: from its midnight, up to (not including) the next one; Mine sends the person", () => {
    expect(appointmentListQuery(store, "2026-12-18", "me", me, 1, "America/New_York")).toEqual({
      rooftopId: store,
      from: "2026-12-18T05:00:00.000Z",
      to: "2026-12-19T05:00:00.000Z",
      userId: me,
      page: 1,
      pageSize: 100,
    });
    expect(appointmentListQuery(store, "2026-12-18", "everyone", me, 2, "America/Los_Angeles")).toEqual({
      rooftopId: store,
      from: "2026-12-18T08:00:00.000Z",
      to: "2026-12-19T08:00:00.000Z",
      page: 2,
      pageSize: 100,
    });
  });

  it("Moves a day back and forth across months, years and a daylight-saving change", () => {
    expect(shiftDay("2026-12-18", 1)).toBe("2026-12-19");
    expect(shiftDay("2026-12-31", 1)).toBe("2027-01-01");
    expect(shiftDay("2026-03-01", -1)).toBe("2026-02-28");
    expect(shiftDay("2026-03-08", 1)).toBe("2026-03-09");
    expect(shiftDay("2026-11-01", -1)).toBe("2026-10-31");
  });

  it("Mine or everyone: what the person chose, else everyone for someone who assigns at the store and mine for others", () => {
    expect(whoseShown(filters(), true)).toBe("everyone");
    expect(whoseShown(filters(), false)).toBe("me");
    expect(whoseShown(filters({ whose: "me" }), true)).toBe("me");
    expect(whoseShown(filters({ whose: "everyone" }), false)).toBe("everyone");
  });

  it("Another store than the kept one starts from page 1 with the same day and choice", () => {
    const kept = { storeId: store, filters: filters({ day: "2026-12-21", whose: "me", page: 2 }) };
    expect(arrivalAppointmentFilters(kept, store.toUpperCase())).toEqual(kept.filters);
    expect(arrivalAppointmentFilters(kept, other)).toEqual(filters({ day: "2026-12-21", whose: "me", page: 1 }));
    expect(arrivalAppointmentFilters({ storeId: undefined, filters: defaultAppointmentFilters }, other)).toEqual(defaultAppointmentFilters);
  });

  it("Pages of one day and choice are one list", () => {
    expect(samePagesOf(filters({ page: 1 }), filters({ page: 2 }))).toBe(true);
    expect(samePagesOf(filters(), filters({ day: "2026-12-19" }))).toBe(false);
    expect(samePagesOf(filters(), filters({ whose: "me" }))).toBe(false);
  });
});
