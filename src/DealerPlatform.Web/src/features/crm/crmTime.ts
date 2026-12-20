/**
 * Time in the CRM area (design 5.1, 8): "today" is the store's day, and times are shown in the store's time zone. Every function takes
 * the zone (an IANA id such as "America/New_York") and the instant explicitly, so nothing depends on the computer's own zone; the time
 * "now" always comes from the area's injected clock (`useCrmArea().now`), never from here. A zone of "" means the runtime's own zone
 * (the viewer's): callers normally pass `useCrmArea().storeZone`, which is already the viewer's zone when the store has none.
 *
 * Dates read "18 Dec 2026" and times "8:00 AM". Month names are written out here, as in `src/app/dates.ts`, rather than taken from
 * `Intl`, whose short month names differ between versions.
 */
const months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"] as const;

const formatters = new Map<string, Intl.DateTimeFormat>();

/** One cached formatter per zone, giving the numeric parts of an instant on that zone's clock (24-hour). */
function partsFormatter(zone: string): Intl.DateTimeFormat {
  let formatter = formatters.get(zone);
  if (formatter === undefined) {
    formatter = new Intl.DateTimeFormat("en-US", {
      ...(zone === "" ? {} : { timeZone: zone }),
      year: "numeric",
      month: "numeric",
      day: "numeric",
      hour: "numeric",
      minute: "numeric",
      second: "numeric",
      hourCycle: "h23",
    });
    formatters.set(zone, formatter);
  }
  return formatter;
}

interface WallClock {
  year: number;
  month: number;
  day: number;
  hour: number;
  minute: number;
  second: number;
}

/** The wall clock in `zone` at `instant`. */
function wallClock(instant: Date, zone: string): WallClock {
  const parts = partsFormatter(zone).formatToParts(instant);
  const part = (type: Intl.DateTimeFormatPartTypes) => Number(parts.find((p) => p.type === type)?.value ?? "0");
  return { year: part("year"), month: part("month"), day: part("day"), hour: part("hour") % 24, minute: part("minute"), second: part("second") };
}

/** The zone's offset from UTC at `instant`, in milliseconds (local minus UTC). */
function offsetAt(instant: Date, zone: string): number {
  const c = wallClock(instant, zone);
  const asUtc = Date.UTC(c.year, c.month - 1, c.day, c.hour, c.minute, c.second);
  return asUtc - Math.floor(instant.getTime() / 1000) * 1000;
}

const pad = (value: number) => String(value).padStart(2, "0");

/** The store's calendar day at `now`, as "yyyy-MM-dd". */
export function storeToday(now: Date, zone: string): string {
  const c = wallClock(now, zone);
  return `${String(c.year)}-${pad(c.month)}-${pad(c.day)}`;
}

/** The instant at which the local wall clock in `zone` reads midnight at the start of `year-month-day`. */
function localMidnight(year: number, month: number, day: number, zone: string): Date {
  const wall = Date.UTC(year, month - 1, day);
  // Two rounds settle the offset on either side of a daylight-saving change (midnight itself is never skipped in these zones).
  let guess = wall - offsetAt(new Date(wall), zone);
  guess = wall - offsetAt(new Date(guess), zone);
  return new Date(guess);
}

/** The UTC instants that bound the store's day `day` ("yyyy-MM-dd"): `[from, to)`, 23 or 25 hours long on a daylight-saving change. */
export function storeDayRange(day: string, zone: string): { from: string; to: string } {
  const [year = 0, month = 1, date = 1] = day.split("-").map(Number);
  const from = localMidnight(year, month, date, zone);
  const next = new Date(Date.UTC(year, month - 1, date + 1));
  const to = localMidnight(next.getUTCFullYear(), next.getUTCMonth() + 1, next.getUTCDate(), zone);
  return { from: from.toISOString(), to: to.toISOString() };
}

/** "8:00 AM": the time of `instant` on the store's clock; "" if it is not a date. */
export function formatStoreTime(instant: string, zone: string): string {
  const date = new Date(instant);
  if (Number.isNaN(date.getTime())) return "";
  const c = wallClock(date, zone);
  const hour12 = c.hour % 12 === 0 ? 12 : c.hour % 12;
  return `${String(hour12)}:${pad(c.minute)} ${c.hour < 12 ? "AM" : "PM"}`;
}

/** "18 Dec 2026": the store's calendar day of `instant`; "" if it is not a date. */
export function formatStoreDate(instant: string, zone: string): string {
  const date = new Date(instant);
  if (Number.isNaN(date.getTime())) return "";
  const c = wallClock(date, zone);
  return `${String(c.day)} ${months[c.month - 1] ?? ""} ${String(c.year)}`;
}

/** "18 Dec 2026, 8:00 AM" on the store's clock; "" if it is not a date. */
export function formatStoreDateTime(instant: string, zone: string): string {
  const day = formatStoreDate(instant, zone);
  return day === "" ? "" : `${day}, ${formatStoreTime(instant, zone)}`;
}

/** "18 Dec 2026" for a calendar day carried as "yyyy-MM-dd" (such as My day's `today`); "" if it is not one. */
export function formatDay(day: string): string {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(day);
  if (match === null) return "";
  return `${String(Number(match[3]))} ${months[Number(match[2]) - 1] ?? ""} ${match[1] ?? ""}`;
}

/** A fixed, recent instant to name zones at (a zone's history can give it another name decades ago; the generic name ignores DST). */
const nameDate = new Date(Date.UTC(2026, 0, 15));

/** The zone's name as people say it: "Eastern Time", "Pacific Time" (the `longGeneric` name); the id itself if `Intl` has none. */
export function zoneName(zone: string): string {
  try {
    const parts = new Intl.DateTimeFormat("en-US", { ...(zone === "" ? {} : { timeZone: zone }), timeZoneName: "longGeneric" }).formatToParts(
      nameDate,
    );
    return parts.find((p) => p.type === "timeZoneName")?.value ?? zone;
  } catch {
    return zone;
  }
}

/** Whether `zone` is an IANA id this browser knows. */
export function isKnownZone(zone: string): boolean {
  if (zone === "") return false;
  try {
    new Intl.DateTimeFormat("en-US", { timeZone: zone });
    return true;
  } catch {
    return false;
  }
}

const minute = 60_000;
const hour = 60 * minute;
const day = 24 * hour;
const count = (n: number, unit: string) => `${String(n)} ${unit}${n === 1 ? "" : "s"}`;

/**
 * How long someone has waited since `since`, at `now`: "Waiting less than a minute" (also for a time a little in the future, when
 * clocks disagree), "Waiting 1 minute" to "Waiting 59 minutes", "Waiting 1 hour" to "Waiting 23 hours", then "Waiting 1 day",
 * "Waiting 3 days". "" if `since` is not a date.
 */
export function waitedFor(since: string, now: Date): string {
  const start = new Date(since);
  if (Number.isNaN(start.getTime())) return "";
  const waited = now.getTime() - start.getTime();
  if (waited < minute) return "Waiting less than a minute";
  if (waited < hour) return `Waiting ${count(Math.floor(waited / minute), "minute")}`;
  if (waited < day) return `Waiting ${count(Math.floor(waited / hour), "hour")}`;
  return `Waiting ${count(Math.floor(waited / day), "day")}`;
}
