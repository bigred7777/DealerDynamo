import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { fakeMe } from "../fakeAccount";
import { problemResponse } from "../handlers";

/**
 * The showroom's up queue for the CRM fake (CRM showroom Task 4), typed from the generated schema and answering as `ShowroomEndpoints`
 * with `UpQueueService` does: 403 when the caller holds the route's permission at no store, 404 for a store outside the stores where they
 * hold it, then the queue's own rules. Joining goes to the bottom; leaving closes the gap; away keeps the place; back restores the status
 * the open visits say; a move swaps two people only while `passingUserId` is still the neighbour that way; every change answers the whole
 * queue. The whole-order operation (`reorderUpQueue`) has no handler: no screen uses it. Made-up people only.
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
  /** How many requests it answers. */
  times: number;
  /** Does the work first, then answers the failure (the answer was lost after the commit). */
  afterCommit?: boolean;
}

export interface ShowroomState {
  /** Each store's queue in order, by store id (lower-case); a member's position is their place in the list. */
  queues: Record<string, QueueMember[]>;
  /** The people a queue can name, by user id. */
  people: Record<string, QueuePerson>;
  /** Each store's visits, by store id (lower-case). One with no `departedAt` is open: its salesperson is with a customer. */
  visits: Record<string, BoardVisit[]>;
  failing: ShowroomFailure[];
}

export interface ShowroomRequest {
  method: string;
  path: string;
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
    failing: [],
  };
}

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

/**
 * Someone logs a walk-in with nobody named, as `StartVisitAsync` does to the queue: the first member who is Available and can take
 * customers is with a customer, at the bottom. Returns who took it (undefined: nobody could, and nothing changed).
 */
export function walkIn(state: ShowroomState, storeId: string, at = "2026-12-18T15:00:00Z"): string | undefined {
  const key = storeId.toLowerCase();
  const queue = state.queues[key] ?? [];
  const taker = queue.find((m) => m.status === "Available" && state.people[m.userId.toLowerCase()]?.canTakeCustomers === true);
  if (taker === undefined) return undefined;
  state.queues[key] = [...queue.filter((m) => m !== taker), { userId: taker.userId, status: "WithCustomer" }];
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
  options: { stores: () => MeRooftop[]; userId: () => string; hold: (request: Request) => Promise<void> },
): HttpHandler[] {
  const base = "/api/showroom/:rooftop/up-queue";

  /** The route's checks in the server's order, then `change` on the store's queue; a Response from it is a refusal. */
  const answer = async (
    request: Request,
    storeId: string,
    permission: string,
    change?: (queue: QueueMember[], body: Record<string, unknown>) => QueueMember[] | Response,
  ): Promise<Response> => {
    const raw = request.method === "GET" ? "" : await request.clone().text();
    const body: unknown = raw === "" ? undefined : JSON.parse(raw);
    const path = new URL(request.url).pathname;
    requests.push({ method: request.method, path, body });
    await options.hold(request);
    const failure = state.failing.find((f) => f.times > 0 && f.method === request.method && path.endsWith(f.path));
    if (failure !== undefined) failure.times -= 1;
    const failed = () => failure?.status === 0 ? HttpResponse.error() : problemResponse(failure?.status ?? 500, failure?.slug ?? "server-error", failure?.title ?? "Refused.");
    if (failure !== undefined && failure.afterCommit !== true) return failed();
    if (!options.stores().some((s) => s.permissions.includes(permission))) return problemResponse(403, "forbidden", "Access denied.");
    const store = options.stores().find((s) => same(s.rooftopId, storeId));
    if (store === undefined || !store.permissions.includes(permission)) return problemResponse(404, "not-found", "The rooftop was not found.");
    const key = storeId.toLowerCase();
    if (change !== undefined) {
      const next = change([...(state.queues[key] ?? [])], typeof body === "object" && body !== null ? (body as Record<string, unknown>) : {});
      if (next instanceof Response) return next;
      state.queues[key] = next;
    }
    return failure !== undefined ? failed() : HttpResponse.json(queueAnswer(state, storeId));
  };

  const conflict = (title: string) => problemResponse(409, "conflict", title);
  const noMember = () => problemResponse(404, "not-found", "No such member of the up queue.");
  /** `WithCustomer` while they have an open visit at the store, else `Available`. */
  const statusNow = (storeId: string, userId: string): QueueMember["status"] =>
    (state.visits[storeId.toLowerCase()] ?? []).some((v) => v.departedAt === null && v.salespersonId !== null && same(v.salespersonId, userId)) ? "WithCustomer" : "Available";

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
        const errors: Record<string, string[]> = {};
        if (userId === undefined || !uuid.test(userId)) errors["userId"] = ["Required."];
        if (direction !== "up" && direction !== "down") errors["direction"] = ["Must be up or down."];
        if (passing === undefined || !uuid.test(passing)) errors["passingUserId"] = ["Required."];
        if (Object.keys(errors).length > 0) return problemResponse(400, "validation-failed", "One or more validation errors occurred.", { errors });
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
  ];
}
