import type { StoreFilters } from "../area/crmAreaContext";

/**
 * The Store dashboard's days (design 5.2 screen 10): `from` and `to` are the store's calendar days ("yyyy-MM-dd"), both included, as the
 * server takes them (`getCrmDashboard`: at most 366 days counted with both ends). `{ from: "", to: "" }` is the default, the store's
 * month to date, kept as "" so that it follows the store's today (a page left open past midnight, another store). The days live in the
 * page's state and the area's memory only, never in the address, storage or history state.
 */
export interface DashboardRange {
  from: string;
  to: string;
}

export const defaultDashboardRange: DashboardRange = { from: "", to: "" };

/** The server's longest range, both days counted. */
export const maxRangeDays = 366;

export type QuickRange = "monthToDate" | "last7Days" | "lastMonth" | "today";
export const quickRanges: readonly QuickRange[] = ["monthToDate", "last7Days", "lastMonth", "today"];

const dayPattern = /^(\d{4})-(\d{2})-(\d{2})$/;
const pad = (n: number) => String(n).padStart(2, "0");
const format = (at: Date) => `${String(at.getUTCFullYear())}-${pad(at.getUTCMonth() + 1)}-${pad(at.getUTCDate())}`;

/** The day as a UTC midnight, or undefined when it is not a calendar day (30 Feb included). */
function parse(day: string): Date | undefined {
  const match = dayPattern.exec(day);
  if (match === null) return undefined;
  const [y, m, d] = [Number(match[1]), Number(match[2]), Number(match[3])];
  const at = new Date(Date.UTC(y, m - 1, d));
  return at.getUTCFullYear() === y && at.getUTCMonth() === m - 1 && at.getUTCDate() === d ? at : undefined;
}

/** How many days `from..to` covers, both counted. */
export function daysIn(from: string, to: string): number {
  const a = parse(from);
  const b = parse(to);
  if (a === undefined || b === undefined) return Number.NaN;
  return Math.round((b.getTime() - a.getTime()) / 86_400_000) + 1;
}

/** The days a quick choice covers, ending on the store's `today`. */
export function quickRange(choice: QuickRange, today: string): DashboardRange {
  const at = parse(today) ?? new Date(0);
  const y = at.getUTCFullYear();
  const m = at.getUTCMonth();
  switch (choice) {
    case "monthToDate":
      return { from: format(new Date(Date.UTC(y, m, 1))), to: today };
    case "last7Days":
      return { from: format(new Date(Date.UTC(y, m, at.getUTCDate() - 6))), to: today };
    case "lastMonth":
      return { from: format(new Date(Date.UTC(y, m - 1, 1))), to: format(new Date(Date.UTC(y, m, 0))) };
    case "today":
      return { from: today, to: today };
  }
}

/** The days shown for a kept range: the default is the store's month to date. */
export function rangeShown(range: DashboardRange, today: string): DashboardRange {
  return range.from === "" && range.to === "" ? quickRange("monthToDate", today) : range;
}

/** What to keep for days just chosen: month to date is kept as the default, so it follows today. */
export function rangeToKeep(range: DashboardRange, today: string): DashboardRange {
  const month = quickRange("monthToDate", today);
  return range.from === month.from && range.to === month.to ? defaultDashboardRange : range;
}

/** The quick choice the days are, if any (the first in the list's order when two match). */
export function quickOf(range: DashboardRange, today: string): QuickRange | undefined {
  return quickRanges.find((choice) => {
    const days = quickRange(choice, today);
    return days.from === range.from && days.to === range.to;
  });
}

export interface RangeProblem {
  /** The field the person must change. */
  field: "from" | "to";
  problem: "missing" | "order" | "tooLong" | "future";
}

/** What is wrong with typed days before anything is asked (the server's own rules, and no day after the store's today), if anything. */
export function rangeProblem(range: DashboardRange, today: string): RangeProblem | undefined {
  if (parse(range.from) === undefined) return { field: "from", problem: "missing" };
  if (parse(range.to) === undefined) return { field: "to", problem: "missing" };
  if (range.from > today) return { field: "from", problem: "future" };
  if (range.to > today) return { field: "to", problem: "future" };
  if (range.to < range.from) return { field: "to", problem: "order" };
  if (daysIn(range.from, range.to) > maxRangeDays) return { field: "to", problem: "tooLong" };
  return undefined;
}

/** The days to start from on arriving at `storeId`: those kept for the same store, else the default. */
export function arrivalRange(kept: StoreFilters<DashboardRange>, storeId: string): DashboardRange {
  return kept.storeId !== undefined && kept.storeId.toLowerCase() === storeId.toLowerCase() ? kept.filters : defaultDashboardRange;
}
