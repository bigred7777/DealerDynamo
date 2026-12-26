import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { fakeMe } from "../fakeAccount";
import { problemResponse } from "../handlers";
import { customer360, emailPoint, normalizeEmail, normalizePhone, phonePoint, type Customer360, type CustomersState } from "./crmCustomers";

/**
 * The showroom's up queue for the CRM fake (CRM showroom Task 4), typed from the generated schema and answering as `ShowroomEndpoints`
 * with `UpQueueService` does: 403 when the caller holds the route's permission at no store, 404 for a store outside the stores where they
 * hold it, then the queue's own rules. Joining goes to the bottom; leaving closes the gap; away keeps the place; back restores the status
 * the open visits say; a move swaps two people only while `passingUserId` is still the neighbour that way; every change answers the whole
 * queue. The whole-order operation (`reorderUpQueue`) has no handler: no screen uses it. Made-up people only.
 *
 * And its visits (Task 5), as `ShowroomService` answers them: the open ones whatever day they arrived, the newest 200, oldest first; a
 * store day's board by ARRIVAL, ended or not, newest first, 409 at a store with no time zone; ending a visit once, which frees its
 * salesperson only while they are with a customer and have no other open visit there. The store's day is worked out here with `Intl`, not
 * with the app's own `crmTime.ts`.
 *
 * And logging a walk-in (Task 6), as `ShowroomEndpoints.StartAsync`, `StartVisitAsync` and `CustomerMatcher` do: the checks in their order
 * and under their keys, the matching rule, who takes the customer and what happens to the queue. Not modelled: the opportunity's stage and
 * owner, the activities, and phone rules beyond ten digits.
 *
 * And return visits (CRM return visits design 4): a retry key answers the visit it logged; an open visit from an earlier store day is ended
 * when the customer comes back; one from today refuses (at a store with no time zone, one of any day); calling a visit's salesperson, the
 * same one at most once a minute; and handing a visit to the next person up or to the caller. A refusal writes nothing.
 */
type Schemas = components["schemas"];
type MeRooftop = Schemas["MeRooftop"];
export type UpQueueEntry = Schemas["UpQueueEntry"];
export type BoardVisit = Schemas["BoardVisit"];

export interface QueueMember {
  userId: string;
  status: UpQueueEntry["status"];
}

export interface QueuePerson {
  displayName: string;
  /** Active and holding `lead.write` at the store: flip it for someone disabled, or no longer working leads. */
  canTakeCustomers: boolean;
}

export interface ShowroomFailure {
  method: string;
  /** The end of the path, for example "/up-queue/move". */
  path: string;
  /** 0: no answer at all (the connection dropped). */
  status: number;
  slug: string;
  title?: string;
  /** Field messages, for a 400 `validation-failed`. */
  errors?: Record<string, string>;
  /** How many requests it answers. */
  times: number;
  /** Does the work first, then answers the failure (the answer was lost after the commit). */
  afterCommit?: boolean;
}

export interface UsedKey {
  storeId: string;
  visitId: string;
  customerCreated: boolean;
  endedEarlierVisitId: string | null;
}

export interface ShowroomState {
  /** Each store's queue in order, by store id (lower-case); a member's position is their place in the list. */
  queues: Record<string, QueueMember[]>;
  /** The people a queue can name, by user id. */
  people: Record<string, QueuePerson>;
  /** Each store's visits, by store id (lower-case). One with no `departedAt` is open: its salesperson is with a customer. */
  visits: Record<string, BoardVisit[]>;
  /** The retry keys used so far, by key (lower-case), with what the first answer said of the visit each logged. */
  keys: Record<string, UsedKey>;
  /** The calls sent to visits' salespeople, in order. */
  calls: { visitId: string; salespersonId: string; at: string }[];
  failing: ShowroomFailure[];
  /** The server's time (ISO), for what "today" is and when a visit ends. */
  clock: string;
}

export interface ShowroomRequest {
  method: string;
  path: string;
  /** The query, when there is one. */
  query?: Record<string, string> | undefined;
  body: unknown;
}

const id = (group: string, n: number) => `00000000-0000-4000-8${group.padStart(3, "0")}-${n.toString(16).padStart(12, "0")}`;

export const showroomPeople = { me: fakeMe.userId, morgan: id("b0", 2), riley: id("b0", 3), avery: id("b0", 4), pat: id("b0", 5) } as const;

export function emptyShowroom(): ShowroomState {
  return {
    queues: {},
    people: {
      [showroomPeople.me]: { displayName: fakeMe.displayName, canTakeCustomers: true },
      [showroomPeople.morgan]: { displayName: "Morgan Example", canTakeCustomers: true },
      [showroomPeople.riley]: { displayName: "Riley Example", canTakeCustomers: true },
      [showroomPeople.avery]: { displayName: "Avery Fictional", canTakeCustomers: true },
      [showroomPeople.pat]: { displayName: "Pat Sample", canTakeCustomers: true },
    },
    visits: {},
    keys: {},
    calls: [],
    failing: [],
    clock: "2026-12-18T15:00:00Z",
  };
}

const visitors = ["Jordan Sample", "Taylor Mock", "Drew Sample", "Sam Placeholder", "Jamie Example", "Robin Test"];

/** Visit number `n`: open, Fresh, with Riley Example, arrived at 9:25 AM Eastern on 18 Dec 2026 unless said otherwise. */
export function visitOf(n: number, over: Partial<BoardVisit> = {}): BoardVisit {
  return {
    id: id("f6", n),
    customerId: id("c", 600 + n),
    customerName: visitors[(n - 1) % visitors.length] ?? null,
    opportunityId: id("0", 600 + n),
    salespersonId: showroomPeople.riley,
    salespersonName: "Riley Example",
    upType: "Fresh",
    arrivedAt: "2026-12-18T14:25:00Z",
    departedAt: null,
    outcome: null,
    ...over,
  };
}

/** The outcome of a visit the server ended because its customer came back (`ShowroomService.EndedByReturnOutcome`). */
export const endedByReturn = "Ended when the customer came back.";

/** How many open visits the server answers at most (`ShowroomService.MaxOpenVisits`). */
export const maxOpenVisits = 200;

/** The calendar day ("yyyy-MM-dd") of `instant` in `zone`; undefined for no zone or one nobody knows. */
function dayIn(zone: string, instant: string): string | undefined {
  if (zone.trim() === "") return undefined;
  try {
    const parts = new Intl.DateTimeFormat("en-US", { timeZone: zone, year: "numeric", month: "2-digit", day: "2-digit" }).formatToParts(new Date(instant));
    const part = (type: string) => parts.find((p) => p.type === type)?.value ?? "";
    return `${part("year")}-${part("month")}-${part("day")}`;
  } catch {
    return undefined;
  }
}

const newestFirst = (a: BoardVisit, b: BoardVisit) => Date.parse(b.arrivedAt) - Date.parse(a.arrivedAt) || (a.id < b.id ? 1 : -1);

/** A queue of these people in order, each Available unless said otherwise. */
export function queueOf(...members: (string | [userId: string, status: QueueMember["status"]])[]): QueueMember[] {
  return members.map((m) => (typeof m === "string" ? { userId: m, status: "Available" } : { userId: m[0], status: m[1] }));
}

const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/** The queue as the server answers it. */
export function queueAnswer(state: ShowroomState, storeId: string): UpQueueEntry[] {
  return (state.queues[storeId.toLowerCase()] ?? []).map((member, i) => {
    const person = state.people[member.userId.toLowerCase()];
    return {
      userId: member.userId,
      displayName: person?.displayName ?? "Name unavailable",
      position: i + 1,
      status: member.status,
      canTakeCustomers: person?.canTakeCustomers ?? false,
    };
  });
}

/** Who takes a walk-in with nobody named: the first member who is Available and can take customers. */
const takerOf = (state: ShowroomState, queue: QueueMember[]) =>
  queue.find((m) => m.status === "Available" && state.people[m.userId.toLowerCase()]?.canTakeCustomers === true);

/** The queue after `taker` took a customer: they are with a customer, at the bottom. */
const afterTaking = (queue: QueueMember[], taker: QueueMember): QueueMember[] => [...queue.filter((m) => m !== taker), { userId: taker.userId, status: "WithCustomer" }];

/** The existing customer a typed one is (`CustomerMatcher.MatchAsync`): undefined for none; `ambiguous` when a rule found several. */
export function matchCustomer(all: readonly Customer360[], person: { email: string | null; phone: string | null; lastName: string | null }): { found?: Customer360; ambiguous: boolean } {
  const { email, phone, lastName } = person;
  const byEmail = email === null ? [] : all.filter((c) => c.emails.some((e) => e.address === email));
  if (byEmail.length === 1 && byEmail[0] !== undefined) return { found: byEmail[0], ambiguous: false };
  const several = byEmail.length > 1;
  if (phone === null || lastName === null) return { ambiguous: several };
  const byPhone = (several ? byEmail : all).filter((c) => c.phones.some((p) => p.number === phone) && c.lastName?.toUpperCase() === lastName.toUpperCase());
  if (byPhone.length === 1 && byPhone[0] !== undefined) return { found: byPhone[0], ambiguous: false };
  return { ambiguous: several || byPhone.length > 1 };
}

/** A customer's name on a visit (`ShowroomService.RowsAsync`): the person, else the company. */
const nameOnVisit = (c: Customer360) => {
  const person = [c.firstName, c.lastName].filter((part) => part !== null && part.trim() !== "").join(" ");
  return person === "" ? c.companyName : person;
};

/**
 * Someone logs a walk-in with nobody named, as `StartVisitAsync` does to the queue: the first member who is Available and can take
 * customers is with a customer, at the bottom. Returns who took it (undefined: nobody could, and nothing changed).
 */
export function walkIn(state: ShowroomState, storeId: string, at = "2026-12-18T15:00:00Z"): string | undefined {
  const key = storeId.toLowerCase();
  const queue = state.queues[key] ?? [];
  const taker = takerOf(state, queue);
  if (taker === undefined) return undefined;
  state.queues[key] = afterTaking(queue, taker);
  const visits = state.visits[key] ?? [];
  const n = visits.length + 1;
  state.visits[key] = [
    ...visits,
    {
      id: id("f5", n),
      customerId: id("c", 500 + n),
      customerName: "Jordan Sample",
      opportunityId: id("0", 500 + n),
      salespersonId: taker.userId,
      salespersonName: state.people[taker.userId.toLowerCase()]?.displayName ?? null,
      upType: "Fresh",
      arrivedAt: at,
      departedAt: null,
      outcome: null,
    },
  ];
  return taker.userId;
}

const text = (value: unknown) => (typeof value === "string" ? value : undefined);
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function showroomHandlers(
  state: ShowroomState,
  requests: ShowroomRequest[],
  options: { stores: () => MeRooftop[]; userId: () => string; customers: CustomersState; hold: (request: Request) => Promise<void> },
): HttpHandler[] {
  const base = "/api/showroom/:rooftop/up-queue";

  const refused403 = () => problemResponse(403, "forbidden", "Access denied.");
  const noStore = () => problemResponse(404, "not-found", "The rooftop was not found.");

  /** The server's refusal of a body or a query (`PipelineHttp.Invalid`): one sentence for each field. */
  const invalid = (errors: Record<string, string>) => problemResponse(400, "validation-failed", "The request is not valid.", { detail: "One or more fields are invalid.", errors });

  /** Notes the request, then: a failure asked for, 403 for a permission held nowhere, else `work` (a failure `afterCommit` comes after it). */
  const handle = async (request: Request, permission: string, work: (body: Record<string, unknown>) => Response): Promise<Response> => {
    const raw = request.method === "GET" ? "" : await request.clone().text();
    const body: unknown = raw === "" ? undefined : JSON.parse(raw);
    const { pathname: path, searchParams } = new URL(request.url);
    requests.push({ method: request.method, path, query: searchParams.size === 0 ? undefined : Object.fromEntries(searchParams), body });
    await options.hold(request);
    const failure = state.failing.find((f) => f.times > 0 && f.method === request.method && path.endsWith(f.path));
    if (failure !== undefined) failure.times -= 1;
    const failed = () =>
      failure?.status === 0
        ? HttpResponse.error()
        : failure?.errors !== undefined
          ? invalid(failure.errors)
          : problemResponse(failure?.status ?? 500, failure?.slug ?? "server-error", failure?.title ?? "Refused.");
    if (failure !== undefined && failure.afterCommit !== true) return failed();
    if (!options.stores().some((s) => s.permissions.includes(permission))) return refused403();
    const answered = work(typeof body === "object" && body !== null ? (body as Record<string, unknown>) : {});
    return failure !== undefined && answered.ok ? failed() : answered;
  };
  /** The caller's store `storeId`, if they hold `permission` there. */
  const storeWith = (storeId: string, permission: string) => options.stores().find((s) => same(s.rooftopId, storeId) && s.permissions.includes(permission));

  /** A queue route: 404 for a store outside the permission, then `change` on the store's queue; a Response from it is a refusal. */
  const answer = (
    request: Request,
    storeId: string,
    permission: string,
    change?: (queue: QueueMember[], body: Record<string, unknown>) => QueueMember[] | Response,
  ): Promise<Response> =>
    handle(request, permission, (body) => {
      if (storeWith(storeId, permission) === undefined) return noStore();
      const key = storeId.toLowerCase();
      if (change !== undefined) {
        const next = change([...(state.queues[key] ?? [])], body);
        if (next instanceof Response) return next;
        state.queues[key] = next;
      }
      return HttpResponse.json(queueAnswer(state, storeId));
    });

  const isDay = (value: string) => /^\d{4}-\d{2}-\d{2}$/.test(value) && !Number.isNaN(Date.parse(value)) && new Date(value).toISOString().startsWith(value);
  const conflict = (title: string) => problemResponse(409, "conflict", title);
  const noMember = () => problemResponse(404, "not-found", "No such member of the up queue.");
  const hasOpen = (visits: BoardVisit[], userId: string) => visits.some((v) => v.departedAt === null && v.salespersonId !== null && same(v.salespersonId, userId));
  /** `WithCustomer` while they have an open visit at the store, else `Available`. */
  const statusNow = (storeId: string, userId: string): QueueMember["status"] => (hasOpen(state.visits[storeId.toLowerCase()] ?? [], userId) ? "WithCustomer" : "Available");
  /** The queue once a visit is no longer `userId`'s: Available where they stand, if they were with a customer and have no other open visit. */
  const freed = (queue: QueueMember[], visits: BoardVisit[], userId: string | null): QueueMember[] =>
    userId === null || hasOpen(visits, userId) ? queue : queue.map((m) => (same(m.userId, userId) && m.status === "WithCustomer" ? { ...m, status: "Available" } : m));
  /** `visit` as it stands once it has ended now. */
  const ended = (visit: BoardVisit, outcome: string): BoardVisit => ({ ...visit, departedAt: Date.parse(state.clock) < Date.parse(visit.arrivedAt) ? visit.arrivedAt : state.clock, outcome });
  const noVisit = () => problemResponse(404, "not-found", "The visit was not found.");
  const nobodyUp = () => problemResponse(409, "no-salesperson-available", "No salesperson is available.", { detail: "Nobody in the up queue is available and able to take customers." });
  /** A visit by its id, at a store where the caller holds `lead.write`. */
  const visitFor = (visitId: string) => {
    const [key, visits] = Object.entries(state.visits).find(([, all]) => all.some((v) => same(v.id, visitId))) ?? [];
    const visit = visits?.find((v) => same(v.id, visitId));
    return key === undefined || visits === undefined || visit === undefined || storeWith(key, "lead.write") === undefined ? undefined : { key, visits, visit };
  };

  type Params = { params: Record<string, string | readonly string[] | undefined>; request: Request };
  const storeOf = ({ params }: Params) => String(params["rooftop"]);
  /** A change of the caller's own row: 409 for someone not in the queue. */
  const own = (change: (queue: QueueMember[], member: QueueMember, storeId: string) => QueueMember[]) => (info: Params) =>
    answer(info.request, storeOf(info), "lead.write", (queue) => {
      const member = queue.find((m) => same(m.userId, options.userId()));
      return member === undefined ? conflict("You are not in the up queue.") : change(queue, member, storeOf(info));
    });
  const withStatus = (queue: QueueMember[], member: QueueMember, status: QueueMember["status"]) => queue.map((m) => (m === member ? { ...m, status } : m));

  return [
    http.get(base, (info) => answer(info.request, storeOf(info), "lead.read")),
    http.post(`${base}/join`, (info) =>
      answer(info.request, storeOf(info), "lead.write", (queue) => {
        const userId = options.userId();
        if (queue.some((m) => same(m.userId, userId))) return conflict("You are already in the up queue.");
        return [...queue, { userId, status: statusNow(storeOf(info), userId) }];
      }),
    ),
    http.post(`${base}/leave`, own((queue, member) => queue.filter((m) => m !== member))),
    http.post(`${base}/away`, own((queue, member) => withStatus(queue, member, "Away"))),
    http.post(`${base}/back`, own((queue, member, storeId) => (member.status === "Away" ? withStatus(queue, member, statusNow(storeId, member.userId)) : queue))),
    http.post(`${base}/move`, (info) =>
      answer(info.request, storeOf(info), "lead.assign", (queue, body) => {
        const [userId, direction, passing] = [text(body["userId"]), text(body["direction"]), text(body["passingUserId"])];
        const errors: Record<string, string> = {};
        if (userId === undefined || !uuid.test(userId)) errors["userId"] = "Required.";
        if (direction !== "up" && direction !== "down") errors["direction"] = "Must be up or down.";
        if (passing === undefined || !uuid.test(passing)) errors["passingUserId"] = "Required.";
        if (Object.keys(errors).length > 0) return invalid(errors);
        const from = queue.findIndex((m) => same(m.userId, userId ?? ""));
        const member = queue[from];
        if (member === undefined) return noMember();
        const to = direction === "up" ? from - 1 : from + 1;
        const neighbour = queue[to];
        if (neighbour === undefined || !same(neighbour.userId, passing ?? "")) return conflict("The queue changed.");
        queue[to] = member;
        queue[from] = neighbour;
        return queue;
      }),
    ),
    http.delete(`${base}/:userId`, (info) =>
      answer(info.request, storeOf(info), "lead.assign", (queue) => {
        const left = queue.filter((m) => !same(m.userId, String(info.params["userId"])));
        return left.length === queue.length ? noMember() : left;
      }),
    ),
    http.get("/api/showroom/:rooftop/open-visits", (info) =>
      handle(info.request, "lead.read", () => {
        const storeId = storeOf(info);
        if (storeWith(storeId, "lead.read") === undefined) return noStore();
        const open = (state.visits[storeId.toLowerCase()] ?? []).filter((v) => v.departedAt === null).sort(newestFirst);
        return HttpResponse.json({ visits: open.slice(0, maxOpenVisits).reverse(), more: open.length > maxOpenVisits });
      }),
    ),
    http.get("/api/showroom/:rooftop/board", (info) =>
      handle(info.request, "lead.read", () => {
        const store = storeWith(storeOf(info), "lead.read");
        if (store === undefined) return noStore();
        const asked = new URL(info.request.url).searchParams.get("date") ?? undefined;
        if (asked !== undefined && (!isDay(asked) || asked < "1900-01-01" || asked > "9998-12-31")) return invalid({ date: "Must be a date (yyyy-MM-dd) from 1900-01-01 to 9998-12-31." });
        const today = dayIn(store.timeZone, state.clock);
        if (today === undefined) return problemResponse(409, "no-time-zone", "The store has no time zone.");
        const visits = (state.visits[store.rooftopId.toLowerCase()] ?? []).filter((v) => dayIn(store.timeZone, v.arrivedAt) === (asked ?? today));
        return HttpResponse.json(visits.sort(newestFirst));
      }),
    ),
    http.post("/api/showroom/visits", (info) =>
      handle(info.request, "lead.write", (body) => {
        const storeId = text(body["rooftopId"]);
        if (storeId === undefined) return invalid({ rooftopId: "Required." });
        const store = storeWith(storeId, "lead.write");
        if (store === undefined) return noStore();
        const key = storeId.toLowerCase();
        const errors: Record<string, string> = {};
        const upType = (["Fresh", "BeBack", "Appointment"] as const).find((t) => t.toLowerCase() === text(body["upType"])?.trim().toLowerCase());
        if (upType === undefined) errors["upType"] = "Must be one of Fresh, BeBack, Appointment.";
        const given = text(body["customerId"]);
        const typed = typeof body["newCustomer"] === "object" && body["newCustomer"] !== null ? (body["newCustomer"] as Record<string, unknown>) : undefined;
        const clean = (name: string) => {
          const value = text(typed?.[name])?.trim() ?? "";
          return value === "" ? null : value;
        };
        const [firstName, lastName, rawPhone, rawEmail] = [clean("firstName"), clean("lastName"), clean("phone"), clean("email")];
        const phone = rawPhone === null ? null : normalizePhone(rawPhone);
        const email = rawEmail === null ? null : normalizeEmail(rawEmail);
        if ((given === undefined) === (typed === undefined)) errors["customerId"] = "Give either customerId or newCustomer.";
        else if (typed !== undefined) {
          if (firstName === null && lastName === null) errors["newCustomer.lastName"] = "A first or last name is required.";
          if ((firstName?.length ?? 0) > 100) errors["newCustomer.firstName"] = "At most 100 characters.";
          if ((lastName?.length ?? 0) > 100) errors["newCustomer.lastName"] = "At most 100 characters.";
          if (rawPhone !== null && phone === null) errors["newCustomer.phone"] = "Not a valid phone number.";
          if (rawEmail !== null && email === null) errors["newCustomer.email"] = "Not a valid email address.";
        }
        const opportunity = text(body["opportunityId"]);
        if (typed !== undefined && opportunity !== undefined) errors["opportunityId"] = "A new customer has no opportunity yet.";
        const clientKey = text(body["clientKey"])?.toLowerCase();
        if (clientKey === "00000000-0000-0000-0000-000000000000") errors["clientKey"] = "Must not be all zeros.";
        if (upType === undefined || Object.keys(errors).length > 0) return invalid(errors);

        // A walk-in that was logged already, before any other check.
        const used = clientKey === undefined ? undefined : state.keys[clientKey];
        if (used !== undefined) {
          const logged = state.visits[key]?.find((v) => same(v.id, used.visitId));
          if (used.storeId !== key || logged === undefined || (given !== undefined && !same(given, logged.customerId))) return conflict("This walk-in's key belongs to another visit.");
          const { customerCreated, endedEarlierVisitId } = used;
          const { id: visitId, customerId, opportunityId, salespersonId } = logged;
          return HttpResponse.json({ visitId, customerId, opportunityId, salespersonId, customerCreated, replayed: true, endedEarlierVisitId }, { status: 201 });
        }

        // Everything that can refuse the walk-in, before anything is written.
        const { customers } = options.customers;
        const named = text(body["salespersonId"]);
        if (named !== undefined && state.people[named.toLowerCase()]?.canTakeCustomers !== true) {
          errors["salespersonId"] = "The salesperson must be an active user holding lead.write at the rooftop.";
        }
        let customer = given === undefined ? undefined : customers.find((c) => same(c.id, given));
        if (given !== undefined && customer === undefined) errors["customerId"] = "No such customer.";
        if (Object.keys(errors).length > 0) return invalid(errors);
        const match = customer === undefined ? matchCustomer(customers, { email, phone, lastName }) : { found: customer, ambiguous: false };
        customer = match.found;

        // Their open visits here: one from today refuses, and one whose day nobody can tell; older ones end.
        const today = dayIn(store.timeZone, state.clock);
        const mine = (state.visits[key] ?? []).filter((v) => v.departedAt === null && customer !== undefined && same(v.customerId, customer.id)).sort(newestFirst);
        const [newest] = mine;
        if (newest !== undefined && mine.some((v) => today === undefined || (dayIn(store.timeZone, v.arrivedAt) ?? today) >= today)) {
          const { id: visitId, arrivedAt, salespersonId } = newest;
          return problemResponse(409, "customer-already-in-showroom", "The customer is in the showroom already.", { visitId, arrivedAt, salespersonId });
        }
        let visits = (state.visits[key] ?? []).map((v) => (mine.includes(v) ? ended(v, endedByReturn) : v));
        let queue = state.queues[key] ?? [];
        for (const { salespersonId } of mine) queue = freed(queue, visits, salespersonId);

        const taker = named === undefined ? takerOf(state, queue) : queue.find((m) => same(m.userId, named));
        const salespersonId = named ?? taker?.userId;
        if (salespersonId === undefined) return nobodyUp();

        const n = 700 + Object.values(state.visits).flat().length;
        const created = customer === undefined;
        customer ??= customer360(1, { id: id("c", n), firstName, lastName, source: "Showroom", possibleDuplicate: match.ambiguous, primaryRooftopId: storeId, ssnLast4: null, sensitiveRowVersion: null, emails: [], phones: [] });
        if (created) customers.push(customer);
        // A match gets the points it did not have; a primary stays the primary.
        if (email !== null && !customer.emails.some((e) => e.address === email)) customer.emails.push(emailPoint(n, { address: email, label: "Other", isPrimary: created }));
        if (phone !== null && !customer.phones.some((p) => p.number === phone)) customer.phones.push(phonePoint(n, { number: phone, label: "Mobile", isPrimary: created }));
        if (taker !== undefined) queue = afterTaking(queue, taker);
        const visit: BoardVisit = {
          id: id("f7", n),
          customerId: customer.id,
          customerName: nameOnVisit(customer),
          opportunityId: opportunity ?? id("0", n),
          salespersonId,
          salespersonName: state.people[salespersonId.toLowerCase()]?.displayName ?? null,
          upType,
          arrivedAt: state.clock,
          departedAt: null,
          outcome: null,
        };
        visits = [...visits, visit];
        state.visits[key] = visits;
        state.queues[key] = queue;
        const endedEarlierVisitId = newest?.id ?? null;
        if (clientKey !== undefined) state.keys[clientKey] = { storeId: key, visitId: visit.id, customerCreated: created, endedEarlierVisitId };
        return HttpResponse.json(
          { visitId: visit.id, customerId: customer.id, opportunityId: visit.opportunityId, salespersonId, customerCreated: created, replayed: false, endedEarlierVisitId },
          { status: 201 },
        );
      }),
    ),
    http.post("/api/showroom/visits/:visitId/depart", (info) =>
      handle(info.request, "lead.write", (body) => {
        const outcome = (text(body["outcome"]) ?? "").trim();
        if (outcome === "" || outcome.length > 200) return invalid({ outcome: "Required, at most 200 characters." });
        const found = visitFor(String(info.params["visitId"]));
        if (found === undefined) return noVisit();
        const { key, visit } = found;
        if (visit.departedAt !== null) return problemResponse(409, "visit-already-ended", "The visit has already ended.");
        const visits = found.visits.map((v) => (v === visit ? ended(v, outcome) : v));
        state.visits[key] = visits;
        state.queues[key] = freed(state.queues[key] ?? [], visits, visit.salespersonId);
        return HttpResponse.json({ visitId: visit.id });
      }),
    ),
    http.post("/api/showroom/visits/:visitId/call", (info) =>
      handle(info.request, "lead.write", () => {
        const found = visitFor(String(info.params["visitId"]));
        if (found === undefined) return noVisit();
        const { id: visitId, departedAt, salespersonId } = found.visit;
        if (departedAt !== null) return problemResponse(409, "visit-already-ended", "The visit has already ended.");
        const now = Date.parse(state.clock);
        const lately = state.calls.some((c) => same(c.visitId, visitId) && c.salespersonId.toLowerCase() === salespersonId?.toLowerCase() && now - Date.parse(c.at) < 60_000);
        if (salespersonId === null || same(salespersonId, options.userId()) || lately) return HttpResponse.json({ called: false });
        state.calls.push({ visitId, salespersonId, at: state.clock });
        return HttpResponse.json({ called: true });
      }),
    ),
    http.post("/api/showroom/visits/:visitId/handover", (info) =>
      handle(info.request, "lead.write", (body) => {
        const to = text(body["to"]);
        if (to !== "next" && to !== "me") return invalid({ to: "Must be next or me." });
        const found = visitFor(String(info.params["visitId"]));
        if (found === undefined) return noVisit();
        const { key, visit } = found;
        const from = visit.salespersonId;
        if (visit.departedAt !== null || (from?.toLowerCase() ?? null) !== (text(body["expectedSalespersonId"])?.toLowerCase() ?? null)) return conflict("The visit changed.");
        const queue = state.queues[key] ?? [];
        let taker: string;
        let taken: QueueMember[];
        if (to === "next") {
          const next = takerOf(state, queue.filter((m) => from === null || !same(m.userId, from)));
          if (next === undefined) return nobodyUp();
          taker = next.userId;
          taken = afterTaking(queue, next);
        } else {
          taker = options.userId();
          if (from !== null && same(from, taker)) return HttpResponse.json({ salespersonId: taker });
          if (state.people[taker.toLowerCase()]?.canTakeCustomers !== true) return invalid({ to: "You cannot take customers at this store." });
          // Nobody's turn is taken: they stay where they stand.
          taken = queue.map((m) => (same(m.userId, taker) ? { ...m, status: "WithCustomer" } : m));
        }
        const visits = found.visits.map((v) => (v === visit ? { ...v, salespersonId: taker, salespersonName: state.people[taker.toLowerCase()]?.displayName ?? null } : v));
        state.visits[key] = visits;
        state.queues[key] = freed(taken, visits, from);
        return HttpResponse.json({ salespersonId: taker });
      }),
    ),
  ];
}
