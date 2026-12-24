import type { AppointmentItem, BoardVisit, OpenVisits, StartVisitRequest, UpQueueEntry } from "../crmTypes";

/** What the up queue, today's appointments and the open visits say about a walk-in (CRM showroom design 5.3). Pure. */
const same = (a: string | null, b: string | null) => a !== null && b !== null && a.toLowerCase() === b.toLowerCase();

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

/** The open visit of a customer, by their id. */
export function openVisitOf(open: OpenVisits | undefined, customerId: string): BoardVisit | undefined {
  return open?.visits.find((v) => same(v.customerId, customerId));
}

/** One try to log a walk-in whose outcome nobody could tell: what was sent, and the open visits as they were just before it. */
export interface Attempt {
  /** Set when an existing customer was sent: only a visit of theirs can be this try's. */
  customerId: string | null;
  /** The name that was typed; empty when an existing customer was sent. */
  name: string;
  upType: StartVisitRequest["upType"];
  salespersonId: string | null;
  /** The visits that cannot be this try's (lower-cased ids): those listed before it, and those known to be another walk-in's. */
  known: ReadonlySet<string>;
  /** When the list before it left visits out (all older than its oldest one): the time of that one. */
  cutAt: number | undefined;
}

type Sent = Pick<StartVisitRequest, "customerId" | "upType" | "salespersonId"> & Partial<Pick<StartVisitRequest, "newCustomer">>;

/** `open` undefined: the open visits had not been read, so any visit may be this try's. */
export function attemptOf(open: OpenVisits | undefined, sent: Sent): Attempt {
  return {
    customerId: sent.customerId ?? null,
    name: `${sent.newCustomer?.firstName ?? ""} ${sent.newCustomer?.lastName ?? ""}`,
    upType: sent.upType ?? null,
    salespersonId: sent.salespersonId ?? null,
    known: new Set(open?.visits.map((v) => v.id.toLowerCase())),
    cutAt: open?.more === true ? Math.min(...open.visits.map((v) => Date.parse(v.arrivedAt))) : undefined,
  };
}

/** The tries left once a walk-in went through: none for that customer or typed name, and its visit is not taken for another one's. */
export function settledBy(attempts: readonly Attempt[], saved: { visitId: string; customerId: string; name: string }): Attempt[] {
  return attempts
    .filter((a) => !same(a.customerId, saved.customerId) && !sameName(a.name, saved.name))
    .map((a) => ({ ...a, known: new Set([...a.known, saved.visitId.toLowerCase()]) }));
}

/**
 * The open visits that may be the one `attempt` logged: not there before it, for the reason and with the salesperson it sent. A visit's
 * time is asked only when the list before was cut off at 200: one older than all of those may have been there. (Not otherwise: two
 * servers' clocks can differ, so a new visit can say it began before one already listed.) This computer's clock is never used.
 */
export function begunSince(open: OpenVisits | undefined, attempt: Attempt): BoardVisit[] {
  const { known, cutAt, customerId, salespersonId, upType } = attempt;
  return (open?.visits ?? []).filter(
    (v) =>
      !known.has(v.id.toLowerCase()) &&
      (cutAt === undefined || Date.parse(v.arrivedAt) >= cutAt) &&
      v.upType === upType &&
      (salespersonId === null || same(v.salespersonId, salespersonId)) &&
      (customerId === null || same(v.customerId, customerId)),
  );
}

const plain = (name: string) => name.trim().replace(/\s+/g, " ").toLowerCase();

/** Whether two names read the same, whatever their letter case and spaces; nobody's name is never the same. */
export function sameName(a: string, b: string): boolean {
  return plain(a) !== "" && plain(a) === plain(b);
}
