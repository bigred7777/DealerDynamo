/**
 * Dates as the console shows them: "9 Dec 2026".
 *
 * Two kinds of date, never mixed:
 * - An instant (such as a dealer's created date) is shown as the viewer's local calendar day: `formatDate` (a contract period's
 *   start or end: `formatPeriodDate`).
 * - A calendar day (such as a trial end) is carried by the API as the last second of that day in UTC (`YYYY-MM-DDT23:59:59Z`) and
 *   read back by its UTC calendar date, shown the same to every viewer wherever they are: `formatUtcDate`, `isBeforeUtcDay`.
 *   Build one from a date input with `utcDayToInstant`, fill a date input with `utcDayOf`, and check a chosen day with
 *   `isFutureUtcDay`. The last second (not midnight) is so the server, which refuses a trial end at or before its own clock,
 *   accepts every day after the viewer's local today, in every time zone. Older values at another time of day (midnight UTC) are
 *   read by their UTC calendar date the same way.
 *
 * Month names are written out here rather than taken from `Intl`, whose short month names differ between locales and versions
 * ("Sep" or "Sept").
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

/**
 * A contract period's start or end (an instant): "10 Dec 2026". A start at 00:00 UTC (a later day chosen as a date) reads by its UTC
 * date for every viewer; any other instant (a change that started "today", at the moment it was saved) reads as the viewer's local
 * date, so a change saved in the evening in New York does not show tomorrow's date.
 */
export function formatPeriodDate(value: string | Date): string {
  const date = toDate(value);
  if (Number.isNaN(date.getTime())) return "";
  const midnightUtc = date.getUTCHours() === 0 && date.getUTCMinutes() === 0 && date.getUTCSeconds() === 0 && date.getUTCMilliseconds() === 0;
  return midnightUtc ? formatUtcDate(date) : formatDate(date);
}

/** "10 Dec 2026" for the UTC calendar day of `value` (a calendar day, carried as `YYYY-MM-DDT23:59:59Z`); "" if it is not a date. */
export function formatUtcDate(value: string | Date): string {
  const date = toDate(value);
  if (Number.isNaN(date.getTime())) {
    return "";
  }
  return `${String(date.getUTCDate())} ${months[date.getUTCMonth()] ?? ""} ${String(date.getUTCFullYear())}`;
}

/**
 * Whether the calendar day `value` carries (its UTC calendar date, whatever the time of day) is before the viewer's local calendar
 * day `localToday`. So a day ending on 10 Dec has not passed on the viewer's 10 Dec, and has from their 11 Dec, in every time zone.
 */
export function isBeforeUtcDay(value: string | Date, localToday: Date): boolean {
  return utcDay(toDate(value)) < localDay(localToday);
}

const dayPattern = /^(\d{4})-(\d{2})-(\d{2})$/;

/**
 * A calendar day from an `<input type="date">` ("2027-01-15") as the API carries it: the last second of that day in UTC
 * ("2027-01-15T23:59:59Z"). Undefined for an empty or impossible day (such as 30 Feb). Never a local time.
 */
export function utcDayToInstant(day: string): string | undefined {
  const match = dayPattern.exec(day);
  if (match === null) return undefined;
  const [, year, month, date] = match.map(Number) as [number, number, number, number];
  const value = new Date(Date.UTC(year, month - 1, date));
  // Date.UTC rolls an impossible day over into the next month: refuse it instead.
  if (value.getUTCFullYear() !== year || value.getUTCMonth() !== month - 1 || value.getUTCDate() !== date) return undefined;
  return `${day}T23:59:59Z`;
}

/** The value for an `<input type="date">` from a stored calendar day: its UTC date ("2026-12-31"); "" if it is not a date. */
export function utcDayOf(value: string): string {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "";
  const pad = (n: number) => String(n).padStart(2, "0");
  return `${String(date.getUTCFullYear())}-${pad(date.getUTCMonth() + 1)}-${pad(date.getUTCDate())}`;
}

/**
 * Whether a calendar day from a date input ("2027-01-15") may be given as a trial end: it is after the viewer's local today
 * (`localToday`, any time on that day). No instant is compared: carried as 23:59:59 UTC, every such day is still ahead of the
 * server's clock. False for an empty or impossible day.
 */
export function isFutureUtcDay(day: string, localToday: Date): boolean {
  const instant = utcDayToInstant(day);
  return instant !== undefined && utcDay(new Date(instant)) > localDay(localToday);
}

/** The value for an `<input type="date">` `min`: the viewer's local tomorrow ("2026-12-11" on their 10 Dec). */
export function localTomorrowInput(localToday: Date): string {
  const next = new Date(localToday.getFullYear(), localToday.getMonth(), localToday.getDate() + 1);
  const pad = (n: number) => String(n).padStart(2, "0");
  return `${String(next.getFullYear())}-${pad(next.getMonth() + 1)}-${pad(next.getDate())}`;
}

/**
 * Period starts (contract limits) are instants. A start on a later day is carried as the START of that day in UTC
 * ("2027-01-15T00:00:00Z"), shown back by its UTC calendar date (`formatUtcDate`) like every calendar day. Undefined for an empty
 * or impossible day. (A start of "today" is the current instant instead, so it takes effect at once.)
 */
export function utcDayStartInstant(day: string): string | undefined {
  return utcDayToInstant(day) === undefined ? undefined : `${day}T00:00:00Z`;
}

const pad2 = (n: number) => String(n).padStart(2, "0");

/** The first UTC calendar day ("2026-12-12") whose start (00:00 UTC) is at or after `instant`. */
export function firstUtcDayStartingFrom(instant: Date): string {
  const start = Date.UTC(instant.getUTCFullYear(), instant.getUTCMonth(), instant.getUTCDate());
  const day = new Date(instant.getTime() > start ? start + 86_400_000 : start);
  return `${String(day.getUTCFullYear())}-${pad2(day.getUTCMonth() + 1)}-${pad2(day.getUTCDate())}`;
}

/**
 * The earliest day a period may be scheduled to start on (an `<input type="date">` value and `min`), for a viewer whose local
 * today is `localToday`: the first UTC day starting at or after the viewer's next local midnight. So the start (00:00 UTC) is after
 * every instant of the viewer's local today, and never lands in the past on the server's clock, whatever the time of day or zone:
 * west of UTC that can be two days ahead (Honolulu on 10 Dec: 12 Dec), east of UTC it is the local tomorrow (Sydney on 11 Dec:
 * 12 Dec). Anything sooner is "Today".
 */
export function earliestScheduledStartDay(localToday: Date): string {
  return firstUtcDayStartingFrom(new Date(localToday.getFullYear(), localToday.getMonth(), localToday.getDate() + 1));
}

/** Whether `day` (a date input value) may be a scheduled start for a viewer whose local today is `localToday`. */
export function isSchedulableStartDay(day: string, localToday: Date): boolean {
  return utcDayStartInstant(day) !== undefined && day >= earliestScheduledStartDay(localToday);
}

/**
 * A time of day as staff read it: "08:00" → "8:00 AM", "21:00" → "9:00 PM", "00:05" → "12:05 AM"; anything that is not "H:mm" or
 * "HH:mm" comes back as it is. A time of day has no zone of its own: say which zone it is read in beside it (see `timeOfDayIn`).
 */
export function formatTimeOfDay(value: string): string {
  const match = /^(\d{1,2}):(\d{2})$/.exec(value);
  if (match === null) return value;
  const hours = Number(match[1]);
  const minutes = match[2] ?? "00";
  if (hours > 23) return value;
  const suffix = hours < 12 ? "AM" : "PM";
  const twelve = hours % 12 === 0 ? 12 : hours % 12;
  return `${String(twelve)}:${minutes} ${suffix}`;
}

/** "10:30 AM (Eastern Time)": a time of day with the name of the zone it is read in, or the time alone when there is no zone name. */
export function timeOfDayIn(value: string, zoneName: string | undefined): string {
  return zoneName === undefined || zoneName === "" ? formatTimeOfDay(value) : `${formatTimeOfDay(value)} (${zoneName})`;
}

/**
 * An instant in the viewer's own time zone, with the zone named: "10 Dec 2026, 10:00 AM EST". "" for a value that is not a date.
 */
export function formatInstant(value: string | Date | number): string {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "";
  const parts = new Intl.DateTimeFormat("en-US", { hour: "numeric", minute: "2-digit", hour12: true, timeZoneName: "short" }).formatToParts(date);
  const part = (type: Intl.DateTimeFormatPartTypes) => parts.find((p) => p.type === type)?.value ?? "";
  return `${formatDate(date)}, ${part("hour")}:${part("minute")} ${part("dayPeriod").toUpperCase()} ${part("timeZoneName")}`;
}
