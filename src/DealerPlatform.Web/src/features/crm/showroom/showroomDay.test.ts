import { describe, expect, it } from "vitest";
import { arrivalDay, dayShown, dayToKeep, dayTyped } from "./showroomDay";

const today = "2026-12-18";

describe("showroomDay", () => {
  it("Today_is_kept_as_the_default_so_it_moves_on_at_midnight", () => {
    expect(dayToKeep(today, today)).toBe("");
    expect(dayShown("", "2026-12-19")).toBe("2026-12-19");
    expect(dayToKeep("2026-12-17", today)).toBe("2026-12-17");
    expect(dayShown("2026-12-17", "2026-12-19")).toBe("2026-12-17");
    // Never a day after today, whatever was kept.
    expect(dayShown("2026-12-19", today)).toBe(today);
  });

  it.each([
    [today, "ok"],
    ["2026-11-30", "ok"],
    ["1900-01-01", "ok"],
    ["2026-12-19", "future"],
    ["2027-01-01", "future"],
    ["12026-12-18", "future"],
    ["", "unfinished"],
    // On the way to 2026.
    ["0002-12-18", "unfinished"],
    ["0202-12-18", "unfinished"],
    ["1899-12-31", "unfinished"],
  ])("Typed_%s_is_%s", (typed, expected) => {
    expect(dayTyped(typed, today)).toBe(expected);
  });

  it("Only_the_same_store_s_day_is_taken_up_again", () => {
    expect(arrivalDay({ storeId: "AB", filters: { day: "2026-12-17" } }, "ab")).toBe("2026-12-17");
    expect(arrivalDay({ storeId: "ab", filters: { day: "2026-12-17" } }, "cd")).toBe("");
    expect(arrivalDay({ storeId: undefined, filters: { day: "" } }, "cd")).toBe("");
  });
});
