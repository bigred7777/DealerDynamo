/**
 * Dates as the console shows them: "9 Dec 2026", in the viewer's local time. Month names are written out here rather than taken from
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

/** Whether the local calendar day of `value` is before the local calendar day of `today` (times of day are ignored). */
export function isBeforeLocalDay(value: string | Date, today: Date): boolean {
  const date = toDate(value);
  const day = (d: Date) => d.getFullYear() * 10_000 + d.getMonth() * 100 + d.getDate();
  return day(date) < day(today);
}
