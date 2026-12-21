import { describe, expect, it } from "vitest";
import {
  allowedTaskFilters,
  anyTaskFilter,
  defaultTaskFilters,
  groupOf,
  presetFrom,
  samePagesOf,
  taskListQuery,
  todayRange,
  type TaskFilters,
} from "./taskListParams";

const eastern = "America/New_York";
const filters = (overrides: Partial<TaskFilters> = {}): TaskFilters => ({ ...defaultTaskFilters, ...overrides });
const morgan = "00000000-0000-4000-80b0-000000000002";

describe("taskListParams", () => {
  it("My day's link reads as mine, open, due today or overdue, page 1; nothing else is read from an address", () => {
    expect(presetFrom("?due=today")).toEqual(filters({ due: "todayOrOverdue" }));
    expect(presetFrom("?due=today&whose=" + morgan)).toEqual(filters({ due: "todayOrOverdue" }));
    expect(presetFrom("?due=Today")).toBeUndefined();
    expect(presetFrom("?status=Completed")).toBeUndefined();
    expect(presetFrom("?whose=" + morgan)).toBeUndefined();
    expect(presetFrom("")).toBeUndefined();
  });

  it("Another person's tasks only for someone who may see them", () => {
    expect(allowedTaskFilters(filters({ whose: morgan, page: 3 }), false)).toEqual(filters());
    expect(allowedTaskFilters(filters({ whose: morgan, page: 3 }), true)).toEqual(filters({ whose: morgan, page: 3 }));
    expect(allowedTaskFilters(filters({ status: "Completed" }), false)).toEqual(filters({ status: "Completed" }));
  });

  it("Today is the store's day: at 03:30 UTC on 19 Dec an Eastern store is still on 18 Dec", () => {
    expect(todayRange(new Date("2026-12-19T03:30:00Z"), eastern)).toEqual({ from: "2026-12-18T05:00:00.000Z", to: "2026-12-19T05:00:00.000Z" });
    expect(todayRange(new Date("2026-12-19T03:30:00Z"), "America/Los_Angeles")).toEqual({ from: "2026-12-18T08:00:00.000Z", to: "2026-12-19T08:00:00.000Z" });
  });

  it("The query sends the person, the status, the page and dueBefore at the store day's end or start", () => {
    const today = todayRange(new Date("2026-12-18T15:00:00Z"), eastern);
    expect(taskListQuery(filters(), today)).toEqual({ assignedTo: "me", status: "Open", page: 1, pageSize: 25 });
    expect(taskListQuery(filters({ due: "todayOrOverdue" }), today)).toMatchObject({ dueBefore: "2026-12-19T05:00:00.000Z" });
    expect(taskListQuery(filters({ due: "overdue" }), today)).toMatchObject({ dueBefore: "2026-12-18T05:00:00.000Z" });
    expect(taskListQuery(filters({ whose: morgan, status: "Cancelled", page: 2 }), today)).toEqual({ assignedTo: morgan, status: "Cancelled", page: 2, pageSize: 25 });
  });

  it("Groups: before the store's midnight is overdue, from it today, from the next midnight later; no due date apart", () => {
    const today = todayRange(new Date("2026-12-18T15:00:00Z"), eastern);
    expect(groupOf("2026-12-18T04:59:00Z", today)).toBe("overdue");
    expect(groupOf("2026-12-18T05:00:00Z", today)).toBe("today");
    expect(groupOf("2026-12-19T04:59:00Z", today)).toBe("today");
    expect(groupOf("2026-12-19T05:00:00Z", today)).toBe("later");
    expect(groupOf(null, today)).toBe("none");
  });

  it("Knows when a filter is set and when two filter sets are pages of one list", () => {
    expect(anyTaskFilter(filters())).toBe(false);
    expect(anyTaskFilter(filters({ whose: morgan }))).toBe(false);
    expect(anyTaskFilter(filters({ status: "Completed" }))).toBe(true);
    expect(anyTaskFilter(filters({ due: "overdue" }))).toBe(true);
    expect(samePagesOf(filters({ page: 1 }), filters({ page: 4 }))).toBe(true);
    expect(samePagesOf(filters(), filters({ whose: morgan }))).toBe(false);
    expect(samePagesOf(filters(), filters({ due: "overdue" }))).toBe(false);
    expect(samePagesOf(filters(), filters({ status: "Completed" }))).toBe(false);
  });
});
