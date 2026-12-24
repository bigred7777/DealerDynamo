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

/** One try to log a walk-in: what was sent, and the open visits as they were just before it. */
export interface Attempt {
  /** Set when an existing customer was sent: only a visit of theirs can be this try's. */
  customerId: string | null;
  upType: StartVisitRequest["upType"];
  salespersonId: string | null;
  /** undefined: the open visits had not been read. */
  before: { ids: ReadonlySet<string>; newest: number } | undefined;
}

export function attemptOf(open: OpenVisits | undefined, sent: Pick<StartVisitRequest, "customerId" | "upType" | "salespersonId">): Attempt {
  return {
    customerId: sent.customerId ?? null,
    upType: sent.upType ?? null,
    salespersonId: sent.salespersonId ?? null,
    before: open && { ids: new Set(open.visits.map((v) => v.id.toLowerCase())), newest: Math.max(...open.visits.map((v) => Date.parse(v.arrivedAt)), Number.NEGATIVE_INFINITY) },
  };
}

/**
 * The open visits that may be the one `attempt` logged: begun since it, for the reason and with the salesperson it sent. Only the server's
 * own times are compared, never this computer's clock. A visit that was cut off by the 200 and came back is older than the newest one
 * seen, so it is not taken for a new one.
 */
export function begunSince(open: OpenVisits | undefined, attempt: Attempt): BoardVisit[] {
  const { before, customerId, salespersonId, upType } = attempt;
  return (open?.visits ?? []).filter(
    (v) =>
      (before === undefined || (!before.ids.has(v.id.toLowerCase()) && Date.parse(v.arrivedAt) >= before.newest)) &&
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
