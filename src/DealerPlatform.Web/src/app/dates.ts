/**
 * Dates as the console shows them: "9 Dec 2026".
 *
 * Two kinds of date, never mixed:
 * - An instant (such as a dealer's created date) is shown as the viewer's local calendar day: `formatDate`, `isBeforeLocalDay`.
 * - A calendar day (such as a trial end) is carried by the API as midnight UTC of that day (`YYYY-MM-DDT00:00:00Z`) and shown as that
 *   UTC calendar date to every viewer, wherever they are: `formatUtcDate`, `isBeforeUtcDay`. A stored value not at midnight UTC
 *   (older data) is read by its UTC calendar date the same way.
 *
 *  Month names are written out here rather than taken from
 * `Intl`, whose short month names differ between locales and versions ("Sep" or "Sept").
 */
const months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"] as const;

function toDate(value: string | Date): Date {
  return typeof value === "string" ? new Date(value) : value;
}

/** "9 Dec 2026" for the local calendar day of `value` (an ISO string from the API, or a Date); "" if it is not a date. */
export function formatDate(value: string | Date): string {
  const date = toDate(value);
  if (Number.isNaN(date.getTime())) {
    return "";
  }
  return `${String(date.getDate())} ${months[date.getMonth()] ?? ""} ${String(date.getFullYear())}`;
}

const localDay = (d: Date) => d.getFullYear() * 10_000 + d.getMonth() * 100 + d.getDate();
const utcDay = (d: Date) => d.getUTCFullYear() * 10_000 + d.getUTCMonth() * 100 + d.getUTCDate();

/** Whether the local calendar day of `value` is before the local calendar day of `today` (times of day are ignored). */
export function isBeforeLocalDay(value: string | Date, today: Date): boolean {
  return localDay(toDate(value)) < localDay(today);
}

/** "10 Dec 2026" for the UTC calendar day of `value` (a calendar day carried as midnight UTC); "" if it is not a date. */
export function formatUtcDate(value: string | Date): string {
  const date = toDate(value);
  if (Number.isNaN(date.getTime())) {
    return "";
  }
  return `${String(date.getUTCDate())} ${months[date.getUTCMonth()] ?? ""} ${String(date.getUTCFullYear())}`;
}

/**
 * Whether the calendar day `value` carries (its UTC calendar date) is before the viewer's local calendar day `localToday`. So a day
 * ending on 10 Dec has not passed on the viewer's 10 Dec, and has from their 11 Dec, in every time zone.
 */
export function isBeforeUtcDay(value: string | Date, localToday: Date): boolean {
  return utcDay(toDate(value)) < localDay(localToday);
}
