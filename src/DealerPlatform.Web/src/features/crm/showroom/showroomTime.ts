/**
 * The times on the Showroom page (CRM showroom design 5.2), in the zone given (the store's). How long someone stayed is real time between
 * two instants, so a clock change does not bend it; "yesterday" is the store's calendar day, not 24 hours. The time now is always passed
 * in (the area's clock).
 */
import { shiftDay } from "../appointments/appointmentListParams";
import { formatDay, formatStoreDateTime, formatStoreTime, storeDayAndTime, storeToday } from "../crmTime";
import { showroomWords } from "./showroomWords";

const words = showroomWords.time;
const minute = 60_000;

/** "35 minutes", "1 hour 5 minutes", "26 hours", in whole minutes; "less than a minute" also when the two clocks disagree. */
export function timeInStore(from: string, to: string): string {
  const stayed = Math.floor((Date.parse(to) - Date.parse(from)) / minute);
  if (Number.isNaN(stayed)) return "";
  if (stayed < 1) return words.lessThanMinute;
  const [hours, minutes] = [Math.floor(stayed / 60), stayed % 60];
  return [hours > 0 ? words.hours(hours) : "", minutes > 0 ? words.minutes(minutes) : ""].filter((part) => part !== "").join(" ");
}

/** The store day someone arrived, when it is before today; undefined for today. */
function earlierDay(arrivedAt: string, now: Date, zone: string): string | undefined {
  const day = storeDayAndTime(arrivedAt, zone)?.day;
  return day !== undefined && day < storeToday(now, zone) ? day : undefined;
}

/** "since yesterday" or "since 16 Dec 2026" for someone who arrived on an earlier store day; undefined for today. */
export function sinceEarlierDay(arrivedAt: string, now: Date, zone: string): string | undefined {
  const day = earlierDay(arrivedAt, now, zone);
  if (day === undefined) return undefined;
  return day === shiftDay(storeToday(now, zone), -1) ? words.sinceYesterday : words.since(formatDay(day));
}

/** "2:10 PM", with the date before it for an arrival on an earlier store day. */
export function whenArrived(arrivedAt: string, now: Date, zone: string): string {
  return earlierDay(arrivedAt, now, zone) === undefined ? formatStoreTime(arrivedAt, zone) : formatStoreDateTime(arrivedAt, zone);
}

/** "1:05 PM to 1:50 PM", with the second date when they left on another store day than they arrived. */
export function stayedFrom(arrivedAt: string, departedAt: string, zone: string): string {
  const sameDay = storeDayAndTime(arrivedAt, zone)?.day === storeDayAndTime(departedAt, zone)?.day;
  return words.range(formatStoreTime(arrivedAt, zone), sameDay ? formatStoreTime(departedAt, zone) : formatStoreDateTime(departedAt, zone));
}
