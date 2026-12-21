import { describe, expect, it } from "vitest";
import {
  arrivalRange,
  daysIn,
  defaultDashboardRange,
  maxRangeDays,
  quickOf,
  quickRange,
  rangeProblem,
  rangeShown,
  rangeToKeep,
} from "./dashboardRange";

/** The dashboard's days (the server's `from` and `to`, both inclusive store days). Today is 18 Dec 2026 unless said. */
const today = "2026-12-18";

describe("dashboardRange", () => {
  it("Counts_days_with_both_ends_included", () => {
    expect(daysIn("2026-12-18", "2026-12-18")).toBe(1);
    expect(daysIn("2026-12-01", "2026-12-18")).toBe(18);
    expect(daysIn("2025-12-18", "2026-12-18")).toBe(366);
    expect(daysIn("2024-02-28", "2024-03-01")).toBe(3);
    expect(maxRangeDays).toBe(366);
  });

  it("Quick_choices_are_store_days_ending_today", () => {
    expect(quickRange("monthToDate", today)).toEqual({ from: "2026-12-01", to: "2026-12-18" });
    expect(quickRange("last7Days", today)).toEqual({ from: "2026-12-12", to: "2026-12-18" });
    expect(quickRange("lastMonth", today)).toEqual({ from: "2026-11-01", to: "2026-11-30" });
    expect(quickRange("today", today)).toEqual({ from: "2026-12-18", to: "2026-12-18" });
    expect(quickRange("lastMonth", "2027-01-01")).toEqual({ from: "2026-12-01", to: "2026-12-31" });
    expect(quickRange("lastMonth", "2028-03-31")).toEqual({ from: "2028-02-01", to: "2028-02-29" });
    expect(quickRange("last7Days", "2027-01-03")).toEqual({ from: "2026-12-28", to: "2027-01-03" });
  });

  it("The_default_is_the_store_s_month_to_date_and_follows_today", () => {
    expect(defaultDashboardRange).toEqual({ from: "", to: "" });
    expect(rangeShown(defaultDashboardRange, today)).toEqual({ from: "2026-12-01", to: "2026-12-18" });
    expect(rangeShown(defaultDashboardRange, "2027-01-01")).toEqual({ from: "2027-01-01", to: "2027-01-01" });
    expect(rangeShown({ from: "2026-11-03", to: "2026-11-09" }, today)).toEqual({ from: "2026-11-03", to: "2026-11-09" });
  });

  it("Month_to_date_is_kept_as_the_default_so_it_follows_today", () => {
    expect(rangeToKeep({ from: "2026-12-01", to: "2026-12-18" }, today)).toEqual(defaultDashboardRange);
    expect(rangeToKeep({ from: "2026-12-12", to: "2026-12-18" }, today)).toEqual({ from: "2026-12-12", to: "2026-12-18" });
  });

  it("Says_which_quick_choice_a_range_is", () => {
    expect(quickOf({ from: "2026-12-01", to: "2026-12-18" }, today)).toBe("monthToDate");
    expect(quickOf({ from: "2026-12-12", to: "2026-12-18" }, today)).toBe("last7Days");
    expect(quickOf({ from: "2026-11-01", to: "2026-11-30" }, today)).toBe("lastMonth");
    expect(quickOf({ from: "2026-12-11", to: "2026-12-18" }, today)).toBeUndefined();
    // On the first of a month, month to date and today are the same days: month to date is said.
    expect(quickOf({ from: "2027-01-01", to: "2027-01-01" }, "2027-01-01")).toBe("monthToDate");
  });

  it("Refuses_a_range_the_server_would_refuse_or_one_after_today", () => {
    expect(rangeProblem({ from: "", to: "2026-12-18" }, today)).toEqual({ field: "from", problem: "missing" });
    expect(rangeProblem({ from: "2026-12-01", to: "" }, today)).toEqual({ field: "to", problem: "missing" });
    expect(rangeProblem({ from: "2026-12-30", to: "2026-12-31" }, "2026-12-31")).toBeUndefined();
    expect(rangeProblem({ from: "2026-12-18", to: "2026-12-17" }, today)).toEqual({ field: "to", problem: "order" });
    expect(rangeProblem({ from: "2025-12-18", to: "2026-12-18" }, today)).toBeUndefined();
    expect(rangeProblem({ from: "2025-12-17", to: "2026-12-18" }, today)).toEqual({ field: "to", problem: "tooLong" });
    expect(rangeProblem({ from: "2026-12-01", to: "2026-12-19" }, today)).toEqual({ field: "to", problem: "future" });
    expect(rangeProblem({ from: "2026-12-19", to: "2026-12-20" }, today)).toEqual({ field: "from", problem: "future" });
    expect(rangeProblem({ from: "2026-02-30", to: "2026-12-18" }, today)).toEqual({ field: "from", problem: "missing" });
  });

  it("Another_store_starts_from_the_default", () => {
    const kept = { storeId: "00000000-0000-4000-8000-0000000000C1", filters: { from: "2026-11-03", to: "2026-11-09" } };
    expect(arrivalRange(kept, "00000000-0000-4000-8000-0000000000c1")).toEqual({ from: "2026-11-03", to: "2026-11-09" });
    expect(arrivalRange(kept, "00000000-0000-4000-8000-0000000000c2")).toEqual(defaultDashboardRange);
    expect(arrivalRange({ storeId: undefined, filters: defaultDashboardRange }, "00000000-0000-4000-8000-0000000000c2")).toEqual(defaultDashboardRange);
  });
});
