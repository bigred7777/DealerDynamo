import { emailKey, phoneKey } from "../customers/customerForm";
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
  /** What was typed, as the server matches it: it finds the same customer by these, whatever name is typed. Undefined: nothing typed. */
  email: string | undefined;
  phone: string | undefined;
  upType: StartVisitRequest["upType"];
  salespersonId: string | null;
  /** The visits that cannot be this try's (lower-cased ids): those listed before it, and those known to be another walk-in's. */
  known: ReadonlySet<string>;
  /** Its visit was shown to the person under the name that was typed: from then on only that name is asked about. */
  told?: true;
  /** The visits (lower-cased ids) that were asked about when the dialog closed: one that begins later cannot be this try's. */
  candidates?: ReadonlySet<string>;
  /** When the list before it left visits out (all older than its oldest one): the time of that one. */
  cutAt: number | undefined;
}

type Sent = Pick<StartVisitRequest, "customerId" | "upType" | "salespersonId"> & Partial<Pick<StartVisitRequest, "newCustomer">>;

/** `open` undefined: the open visits had not been read, so any visit may be this try's. */
export function attemptOf(open: OpenVisits | undefined, sent: Sent): Attempt {
  return {
    customerId: sent.customerId ?? null,
    name: `${sent.newCustomer?.firstName ?? ""} ${sent.newCustomer?.lastName ?? ""}`,
    email: emailKey(sent.newCustomer?.email ?? ""),
    phone: phoneKey(sent.newCustomer?.phone ?? ""),
    upType: sent.upType ?? null,
    salespersonId: sent.salespersonId ?? null,
    known: new Set(open?.visits.map((v) => v.id.toLowerCase())),
    cutAt: open?.more === true ? Math.min(...open.visits.map((v) => Date.parse(v.arrivedAt))) : undefined,
  };
}

/** A walk-in that went through. `apart`: the visits the person had said are somebody else's before it was sent. */
export interface SavedWalkIn {
  visitId: string;
  customerId: string;
  name: string;
  apart: readonly BoardVisit[];
}

/**
 * The tries left once a walk-in went through: none for that customer or typed name. Its visit, and those told apart, are not taken for
 * another try's again, except a visit under the try's own name: that one most likely is the try's.
 */
export function settledBy(attempts: readonly Attempt[], saved: SavedWalkIn): Attempt[] {
  return attempts
    .filter((a) => !same(a.customerId, saved.customerId) && !sameName(a.name, saved.name))
    .map((a) => {
      const others = saved.apart.filter((v) => !sameName(a.name, v.customerName ?? "") && !same(a.customerId, v.customerId));
      return { ...a, known: new Set([...a.known, saved.visitId.toLowerCase(), ...others.map((v) => v.id.toLowerCase())]) };
    });
}

/**
 * The tries left once the dialog has closed. `shown`: the visits it named to the person (lower-cased ids); a try none of whose visits is
 * among them is left as it is. One for a chosen customer who was shown is over (only a list with nothing cut off counts); a typed one whose
 * own name was shown is from now on about that person only, so other people are not held up. One that may have been logged under another
 * name keeps the visits asked about as its only candidates, once the person has seen all there are.
 */
export function afterShown(attempts: readonly Attempt[], open: OpenVisits | undefined, shown: ReadonlySet<string>): Attempt[] {
  const seen = (visit: BoardVisit) => shown.has(visit.id.toLowerCase());
  const whole = open?.more === false;
  return attempts.flatMap((attempt) => {
    if (attempt.customerId !== null) {
      const visit = openVisitOf(open, attempt.customerId);
      return whole && visit !== undefined && seen(visit) ? [] : [attempt];
    }
    const since = begunSince(open, attempt);
    if (ownVisits(since, attempt).some(seen)) return [{ ...attempt, told: true as const }];
    return whole && since.length > 0 && since.every(seen) ? [{ ...attempt, candidates: new Set(since.map((v) => v.id.toLowerCase())) }] : [attempt];
  });
}

const ownVisits = (visits: BoardVisit[], attempt: Attempt) => visits.filter((v) => sameName(attempt.name, v.customerName ?? ""));

/** Who is being logged now: a chosen customer has a name only. */
export interface WhoIsLogged {
  name: string;
  email?: string | undefined;
  phone?: string | undefined;
}

/** Whether a walk-in for `who` may be the one `attempt` was for: after its visit was shown, only by the same name, email or phone. */
export function concerns(attempt: Attempt, who: WhoIsLogged): boolean {
  const { email, phone } = attempt;
  return (
    attempt.told !== true ||
    sameName(attempt.name, who.name) ||
    (email !== undefined && email === emailKey(who.email ?? "")) ||
    (phone !== undefined && phone === phoneKey(who.phone ?? ""))
  );
}

/** The open visits that must be told apart because of `attempt`: the one under its own name when there is one, else all that may be its. */
export function doubtedBy(open: OpenVisits | undefined, attempt: Attempt): BoardVisit[] {
  const since = begunSince(open, attempt);
  const own = ownVisits(since, attempt);
  return own.length > 0 || attempt.told === true ? own : since;
}

/**
 * The open visits that may be the one `attempt` logged: not there before it, for the reason and with the salesperson it sent. A visit's
 * time is asked only when the list before was cut off at 200: one older than all of those may have been there. (Not otherwise: two
 * servers' clocks can differ, so a new visit can say it began before one already listed.) This computer's clock is never used.
 */
export function begunSince(open: OpenVisits | undefined, attempt: Attempt): BoardVisit[] {
  const { known, candidates, cutAt, customerId, salespersonId, upType } = attempt;
  return (open?.visits ?? []).filter(
    (v) =>
      !known.has(v.id.toLowerCase()) &&
      (candidates === undefined || candidates.has(v.id.toLowerCase())) &&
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
