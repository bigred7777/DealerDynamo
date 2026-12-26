import { isKnownZone, storeDayAndTime, storeToday } from "../crmTime";
import type { AppointmentItem, BoardVisit, OpenVisits, UpQueueEntry } from "../crmTypes";

/** What the up queue, today's appointments and the open visits say about a walk-in (CRM showroom design 5.3). Pure. */
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/** Who a walk-in with nobody named goes to: the first member who is Available and can take customers here, as the server picks. */
export function nextUp(queue: readonly UpQueueEntry[]): UpQueueEntry | undefined {
  return queue.find((m) => m.status === "Available" && m.canTakeCustomers);
}

/** The appointment a walk-in is probably here for: Sales, Scheduled or Confirmed; the nearest to `now` when there are more. */
export function todaysAppointment(items: readonly AppointmentItem[], now: Date): AppointmentItem | undefined {
  const away = (a: AppointmentItem) => Math.abs(Date.parse(a.scheduledStart) - now.getTime());
  return items
    .filter((a) => a.type === "Sales" && (a.status === "Scheduled" || a.status === "Confirmed"))
    .reduce<AppointmentItem | undefined>((nearest, a) => (nearest === undefined || away(a) < away(nearest) ? a : nearest), undefined);
}

/**
 * The open visit that stops a walk-in for a customer (CRM return visits design 4.2, 4.3), as far as the page can tell for sure: the newest
 * from the store's today, or of any day at a store with no time zone. One from an earlier day does not: the server ends it when the
 * customer comes back. In a time zone this browser does not know, only the server can say, and nothing stops here.
 */
export function visitThatStops(open: OpenVisits | undefined, customerId: string, timeZone: string, now: Date): BoardVisit | undefined {
  const anyDay = timeZone.trim() === "";
  if (!anyDay && !isKnownZone(timeZone)) return undefined;
  return open?.visits
    .filter((v) => same(v.customerId, customerId) && (anyDay || (storeDayAndTime(v.arrivedAt, timeZone)?.day ?? "") >= storeToday(now, timeZone)))
    .reduce<BoardVisit | undefined>((newest, v) => (newest === undefined || Date.parse(v.arrivedAt) >= Date.parse(newest.arrivedAt) ? v : newest), undefined);
}

/**
 * Whether the open visits on screen say that `visit` has ended. Not when it may only have been cut off: the server answers the 200 newest,
 * so with `more` a visit older than the oldest of them can be missing and still be open.
 */
export function hasLeft(open: OpenVisits | undefined, visit: BoardVisit): boolean {
  if (open === undefined || open.visits.some((v) => same(v.id, visit.id))) return false;
  const oldest = open.visits[0];
  return !(open.more && oldest !== undefined && Date.parse(visit.arrivedAt) <= Date.parse(oldest.arrivedAt));
}

const plain = (name: string) => name.trim().replace(/\s+/g, " ").toLowerCase();

/** Whether two names read the same, whatever their letter case and spaces; nobody's name is never the same. */
export function sameName(a: string, b: string): boolean {
  return plain(a) !== "" && plain(a) === plain(b);
}
