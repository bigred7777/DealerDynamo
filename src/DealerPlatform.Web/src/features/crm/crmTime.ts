/**
 * Time in the CRM area (design 5.1, 8): "today" is the store's day, and times are shown in the store's time zone. Every function takes
 * the zone (an IANA id such as "America/New_York") and the instant explicitly, so nothing depends on the computer's own zone; the time
 * "now" always comes from the area's injected clock (`useCrmArea().now`), never from here. A zone of "" means the runtime's own zone
 * (the viewer's): callers normally pass `useCrmArea().storeZone`, which is already the viewer's zone when the store has none.
 *
 * Dates read "18 Dec 2026" and times "8:00 AM". Month names are written out here, as in `src/app/dates.ts`, rather than taken from
 * `Intl`, whose short month names differ between versions.
 */
import { crmWords } from "./crmWords";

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

const dayMs = 24 * 60 * 60 * 1000;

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
  return `${String(hour12)}:${pad(c.minute)} ${c.hour < 12 ? crmWords.time.am : crmWords.time.pm}`;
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

const weekdays = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"] as const;

/** The parts of a calendar day "yyyy-MM-dd", or undefined when it is not one (including 30 Feb). */
function dayParts(day: string): { year: number; month: number; date: number } | undefined {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(day);
  if (match === null) return undefined;
  const [year, month, date] = [Number(match[1]), Number(match[2]), Number(match[3])];
  const check = new Date(Date.UTC(year, month - 1, date));
  if (check.getUTCFullYear() !== year || check.getUTCMonth() !== month - 1 || check.getUTCDate() !== date) return undefined;
  return { year, month, date };
}

/** The hours and minutes of a time of day "HH:mm" (or "HH:mm:ss", as a time input can give), or undefined when it is not one. */
function timeParts(time: string): { hour: number; minute: number } | undefined {
  const match = /^([01]\d|2[0-3]):([0-5]\d)(:[0-5]\d(\.\d+)?)?$/.exec(time);
  if (match === null) return undefined;
  return { hour: Number(match[1]), minute: Number(match[2]) };
}

/**
 * "Friday, 18 Dec 2026" for a calendar day carried as "yyyy-MM-dd" (a date input's value, the echo beside it); "" if it is not one.
 * The weekday belongs to the day itself, so no zone is involved.
 */
export function formatDayLong(day: string): string {
  const parts = dayParts(day);
  if (parts === undefined) return "";
  const weekday = weekdays[new Date(Date.UTC(parts.year, parts.month - 1, parts.date)).getUTCDay()] ?? "";
  return `${weekday}, ${String(parts.date)} ${months[parts.month - 1] ?? ""} ${String(parts.year)}`;
}

/** "8:00 AM" for a time of day carried as "HH:mm" (a time input's value); "" if it is not one. */
export function formatTimeOfDay(time: string): string {
  const parts = timeParts(time);
  if (parts === undefined) return "";
  const hour12 = parts.hour % 12 === 0 ? 12 : parts.hour % 12;
  return `${String(hour12)}:${pad(parts.minute)} ${parts.hour < 12 ? crmWords.time.am : crmWords.time.pm}`;
}

const sameWall = (instant: number, wall: number, zone: string) => {
  const c = wallClock(new Date(instant), zone);
  return Date.UTC(c.year, c.month - 1, c.day, c.hour, c.minute) === wall;
};

/**
 * The instant (ISO, UTC) at which the store's clock in `zone` reads `time` ("HH:mm") on `day` ("yyyy-MM-dd"): what a task's due time or
 * an appointment's start is sent as. Never built in the viewer's zone. On a daylight-saving change: a time the clocks skip (2:30 AM on
 * the spring change) is taken forward by the gap (3:30 AM); a time that happens twice (1:30 AM on the autumn change) is the first of
 * the two. "" if the day or the time is not one. An edit form sends the record's original instant when the day and time are unchanged
 * (see `storeDayAndTime`).
 */
export function storeInstant(day: string, time: string, zone: string): string {
  const d = dayParts(day);
  const t = timeParts(time);
  if (d === undefined || t === undefined) return "";
  const wall = Date.UTC(d.year, d.month - 1, d.date, t.hour, t.minute);
  // The offsets a day either side: at most one change lies between them in any zone.
  const before = wall - offsetAt(new Date(wall - dayMs), zone);
  const after = wall - offsetAt(new Date(wall + dayMs), zone);
  const fits = [before, after].filter((candidate) => sameWall(candidate, wall, zone));
  // Both fit (no change, or a repeated hour): the earlier. None fits (a skipped hour): the clock before the change, read on, lands
  // the same distance past it.
  const instant = fits.length > 0 ? Math.min(...fits) : before;
  return new Date(instant).toISOString();
}

/**
 * The store's day ("yyyy-MM-dd") and time ("HH:mm") at `instant` in `zone`, to fill a date and a time input; undefined if not a date.
 * Not always reversible: the second of a repeated time (the second 1:30 AM on the autumn change) reads back through `storeInstant` as
 * the first. So an edit form must send the ORIGINAL instant when the day and time are unchanged, and build one only when they changed.
 */
export function storeDayAndTime(instant: string, zone: string): { day: string; time: string } | undefined {
  const date = new Date(instant);
  if (Number.isNaN(date.getTime())) return undefined;
  const c = wallClock(date, zone);
  return { day: `${String(c.year)}-${pad(c.month)}-${pad(c.day)}`, time: `${pad(c.hour)}:${pad(c.minute)}` };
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

/**
 * How long someone has waited since `since`, at `now`: "Waiting less than a minute" (also for a time a little in the future, when
 * clocks disagree), "Waiting 1 minute" to "Waiting 59 minutes", "Waiting 1 hour" to "Waiting 23 hours", then "Waiting 1 day",
 * "Waiting 3 days". "" if `since` is not a date.
 */
export function waitedFor(since: string, now: Date): string {
  const start = new Date(since);
  if (Number.isNaN(start.getTime())) return "";
  const waited = now.getTime() - start.getTime();
  const words = crmWords.waited;
  if (waited < minute) return words.lessThanMinute;
  if (waited < hour) return words.minutes(Math.floor(waited / minute));
  if (waited < day) return words.hours(Math.floor(waited / hour));
  return words.days(Math.floor(waited / day));
}
