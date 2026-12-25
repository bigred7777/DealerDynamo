import type { StoreFilters } from "../area/crmAreaContext";

/** The day of "Left on {day}" as it is kept: "yyyy-MM-dd", or "" for the store's today, so that it moves on at midnight. */
export interface DayChoice {
  day: string;
}

export const defaultDayChoice: DayChoice = { day: "" };

/** The first day the server answers for (`ShowroomService.MinBoardDate`). */
const firstDay = "1900-01-01";

/** The day a kept choice shows; never one after today. */
export function dayShown(kept: string, today: string): string {
  return kept === "" || kept > today ? today : kept;
}

/** What to keep for a day just chosen. */
export function dayToKeep(day: string, today: string): string {
  return day === today ? "" : day;
}

/**
 * What a date field's value is worth. "unfinished": empty, or a year still being typed (a native field passes through 0002, 0020 and 0202
 * on the way to 2026). "future": after the store's today.
 */
export function dayTyped(value: string, today: string): "ok" | "unfinished" | "future" {
  if (/^\d{5,}-/.test(value)) return "future";
  if (!/^\d{4}-\d{2}-\d{2}$/.test(value) || value < firstDay) return "unfinished";
  return value > today ? "future" : "ok";
}

/** The day to start from at `storeId`: the one kept for that store, else today. */
export function arrivalDay(kept: StoreFilters<DayChoice>, storeId: string): string {
  return kept.storeId?.toLowerCase() === storeId.toLowerCase() ? kept.filters.day : "";
}
