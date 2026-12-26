import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { fakeMe } from "../fakeAccount";
import { problemResponse } from "../handlers";
import { customerHandlers, pointConsent, type Customer360, type CustomerRequest, type CustomersState } from "./crmCustomers";
import { messageHandlers, type MessagesState, type SendRequest, type SendingTemplate, type TimelineItem } from "./crmMessages";
import { emptyWork, workHandlers, type WorkRequest, type WorkState } from "./crmWork";
import { emptyLeads, leadHandlers, recordFirstResponse, type LeadRequest, type LeadsState } from "./crmLeads";
import { dashboardHandlers, type CrmDashboard, type DashboardFailure, type DashboardState } from "./crmDashboard";
import { emptyShowroom, showroomHandlers, type ShowroomRequest, type ShowroomState } from "./crmShowroom";

/**
 * A fake of the CRM read endpoints the screens use, typed from the generated schema, answering as the server does (Task 6 for My day):
 * 400 without a store id, 403 when the caller holds `lead.read` nowhere, 404 for a store outside their `lead.read` stores, else the
 * store's answer from `state.myDay`. Later screen tasks extend it. Every value is made up: example.com addresses, 555 numbers.
 */
type Schemas = components["schemas"];
type MeRooftop = Schemas["MeRooftop"];
export type MyDay = Schemas["MyDay"];
export type MyDayLead = Schemas["MyDayLead"];
export type MyDayReply = Schemas["MyDayReply"];
export type TaskItem = Schemas["TaskItem"];
export type AppointmentItem = Schemas["AppointmentItem"];

/** A fixed fake id: `kind` picks the group (two hex digits), `n` the record. */
export function crmId(kind: string, n: number): string {
  return `00000000-0000-4000-8${kind.padStart(3, "0").slice(-3)}-${n.toString(16).padStart(12, "0")}`;
}

export const crmStoreIds = { harbor: crmId("d0", 1), bay: crmId("d0", 2), office: crmId("d0", 3) } as const;

/** The seeded Salesperson's codes (Task 2 report). */
export const salespersonCodes = ["appointment.write", "customer.read", "customer.write", "deal.read", "deal.write", "inventory.read", "lead.read", "lead.write"];
/** A Sales Manager: a salesperson's codes plus assigning, reports and CRM set-up. */
export const managerCodes = [...salespersonCodes, "crm.configure", "lead.assign", "report.read"];

export function crmStore(overrides: Partial<MeRooftop> & Pick<MeRooftop, "rooftopId" | "name">): MeRooftop {
  return { roles: ["Salesperson"], permissions: salespersonCodes, timeZone: "America/New_York", ...overrides };
}

/** The default CRM test store: one Salesperson store, Example Motors, in Eastern Time (as `fakeMe`'s store). */
export const exampleStore = crmStore({ rooftopId: "00000000-0000-4000-8000-0000000000c1", name: "Example Motors" });

/** Made-up customers, by number. */
const customerNames = ["Jordan Sample", "Casey Placeholder", "Riley Example", "Morgan Test", "Avery Fictional", "Quinn Demo", "Taylor Mock", "Drew Sample", "Sam Placeholder", "Jamie Example", "Robin Test", "Alex Fictional"];
export const customerName = (n: number) => customerNames[(n - 1) % customerNames.length] ?? "Jordan Sample";

const minutes = (base: string, delta: number) => new Date(new Date(base).getTime() - delta * 60_000).toISOString();

/** A new lead waiting `waitedMinutes` before `at`. */
export function newLead(n: number, at = "2026-12-18T15:00:00Z", waitedMinutes = 5 * n): MyDayLead {
  return {
    leadId: crmId("1", n),
    customerId: crmId("c", n),
    customerDisplayName: customerName(n),
    leadSourceName: n % 2 === 0 ? "Website form" : "Phone call",
    type: "Sales",
    waitingSince: minutes(at, waitedMinutes),
  };
}

export function reply(n: number, overrides: Partial<MyDayReply> = {}, at = "2026-12-18T15:00:00Z"): MyDayReply {
  return {
    customerId: crmId("c", 100 + n),
    customerDisplayName: customerName(n + 3),
    channel: n % 2 === 0 ? "Email" : "Sms",
    waitingSince: minutes(at, 30 * n),
    leadId: crmId("1", 100 + n),
    ...overrides,
  };
}

export function task(n: number, overrides: Partial<TaskItem> = {}): TaskItem {
  return {
    id: crmId("7", n),
    title: n % 2 === 0 ? "Call back about the trade-in" : "Send the price sheet",
    type: n % 2 === 0 ? "Call" : "Email",
    priority: "Normal",
    status: "Open",
    // 4:00 PM Eastern on 18 Dec 2026.
    dueAt: "2026-12-18T21:00:00Z",
    completedAt: null,
    assignedUserId: "00000000-0000-4000-8000-0000000000b1",
    customerId: crmId("c", 200 + n),
    leadId: crmId("1", 200 + n),
    opportunityId: null,
    rowVersion: "AAAAAAAAB9E=",
    customerDisplayName: customerName(n + 5),
    assignedUserDisplayName: "Dana Example",
    ...overrides,
  };
}

export function appointment(n: number, overrides: Partial<AppointmentItem> = {}): AppointmentItem {
  const start = new Date(Date.UTC(2026, 11, 18, 14 + n, 0)).toISOString();
  const end = new Date(Date.UTC(2026, 11, 18, 15 + n, 0)).toISOString();
  return {
    id: crmId("a", n),
    rooftopId: exampleStore.rooftopId,
    customerId: crmId("c", 300 + n),
    type: "Sales",
    scheduledStart: start,
    scheduledEnd: end,
    userId: "00000000-0000-4000-8000-0000000000b1",
    status: n % 2 === 0 ? "Confirmed" : "Scheduled",
    notes: null,
    reminderDueAt: null,
    reminderSentAt: null,
    rowVersion: "AAAAAAAAB9F=",
    customerDisplayName: customerName(n + 7),
    userDisplayName: "Dana Example",
    ...overrides,
  };
}

const list = <T,>(items: T[], total = items.length) => ({ items, total });

/** A salesperson's day: every list empty, today 18 Dec 2026, no "Replies nobody owns" (no `lead.assign`). */
export function emptyDay(overrides: Partial<MyDay> = {}): MyDay {
  return {
    today: "2026-12-18",
    newLeads: list([]),
    waiting: list([]),
    tasks: list([]),
    appointments: list([]),
    unowned: null,
    ...overrides,
  };
}

/** A full day: some rows in every list; with `more`, new leads and tasks show 10 of 12. */
export function fullDay({ more = false, manager = false }: { more?: boolean; manager?: boolean } = {}): MyDay {
  const range = (count: number) => Array.from({ length: count }, (_, i) => i + 1);
  return {
    today: "2026-12-18",
    newLeads: more ? list(range(10).map((n) => newLead(n)), 12) : list(range(3).map((n) => newLead(n))),
    waiting: list([reply(1), reply(2, { leadId: null })]),
    tasks: more ? list(range(10).map((n) => task(n)), 12) : list([task(1, { priority: "High", dueAt: "2026-12-17T21:00:00Z" }), task(2)]),
    appointments: list([appointment(1), appointment(2)]),
    unowned: manager ? list([reply(5)]) : null,
  };
}

export interface FakeCrmOptions {
  /** The stores `/api/me` lists (to know where the caller holds `lead.read`). Default: `exampleStore`. */
  stores?: MeRooftop[];
  /** My day by store id (lower-case or not). A store with `lead.read` and no entry answers `emptyDay()`. */
  myDay?: Record<string, MyDay>;
  /** The dealership's customers (`crmCustomers.ts`). Default: none. */
  customers?: Customer360[];
  /** Each customer's history, newest first, by customer id (`crmMessages.ts`). Default: none. */
  timeline?: Record<string, TimelineItem[]>;
  /** Sending templates by store id. Default: none. */
  templates?: Record<string, SendingTemplate[]>;
  /** The channels a store has a sender address for, by store id. A store not listed has both. */
  senders?: Record<string, ("Sms" | "Email")[]>;
  /** Tasks, appointments and the people who can be given work (`crmWork.ts`). Default: none, and the signed-in person at every store. */
  work?: Partial<WorkState>;
  /** Leads and opportunities (`crmLeads.ts`). Default: none. */
  leads?: Partial<LeadsState>;
  /** The up queue (`crmShowroom.ts`): queues by store id. Default: every queue empty. Given people are added to the made-up ones. */
  showroom?: Partial<ShowroomState>;
  /** The signed-in person, for changes to their own queue row. Default: `fakeMe`. */
  userId?: string;
  /** The store dashboard's figures by store id (`crmDashboard.ts`). A store with `report.read` and no entry has none. */
  dashboard?: Record<string, CrmDashboard>;
  /** The next dashboard reads answer this problem. */
  dashboardFailing?: DashboardFailure;
}

export interface CrmRequest {
  method: string;
  path: string;
  /** The query string's values (store ids, filters: never a customer's data in these tests). */
  query: Record<string, string>;
}

/** The next `times` My day reads answer this problem (a 5xx is retried by the app twice: give 3 to fail a whole read). */
export interface Failure {
  status: number;
  slug: string;
  title: string;
  times: number;
}

export interface HeldRequest {
  /** Resolves when the held request has arrived. */
  arrived: Promise<void>;
  release: () => void;
}

export interface FakeCrmServer {
  handlers: HttpHandler[];
  requests: CrmRequest[];
  state: {
    stores: MeRooftop[];
    myDay: Record<string, MyDay>;
    failing?: Failure | undefined;
    customers: CustomersState;
    messages: MessagesState;
    work: WorkState;
    leads: LeadsState;
    dashboard: DashboardState;
    showroom: ShowroomState;
  };
  /** Every request to the showroom endpoints, with its body. */
  showroomRequests: ShowroomRequest[];
  /** Every request to the lead and opportunity endpoints, with its body and If-Match header. */
  leadRequests: LeadRequest[];
  /** Every request to the logging, task, appointment and people endpoints, with its body and If-Match header. */
  workRequests: WorkRequest[];
  /** Every send (`POST /api/customers/{id}/messages`) with its body. */
  sends: SendRequest[];
  /** Every request to `/api/customers...`, with its query, body and If-Match header. */
  customerRequests: CustomerRequest[];
  /** Holds the next request to `method path` until released (a loading state). */
  hold: (method: string, path: string) => HeldRequest;
  /** How many `getMyDay` reads were made, per store id (lower-case). */
  myDayReads: (storeId?: string) => number;
  /** Every `getCrmDashboard` request's query, in order. */
  dashboardReads: () => Record<string, string>[];
}

function showroomState(given: Partial<ShowroomState> = {}): ShowroomState {
  const { people, queues, visits, keys, calls, failing, clock } = structuredClone(given);
  const byStore = <T,>(values: Record<string, T> = {}) => Object.fromEntries(Object.entries(values).map(([id, value]) => [id.toLowerCase(), value]));
  const made = emptyShowroom();
  return { queues: byStore(queues), visits: byStore(visits), people: { ...made.people, ...people }, keys: byStore(keys), calls: calls ?? [], failing: failing ?? [], clock: clock ?? made.clock };
}

export function fakeCrmServer(options: FakeCrmOptions = {}): FakeCrmServer {
  const state: FakeCrmServer["state"] = {
    stores: options.stores ?? [exampleStore],
    myDay: Object.fromEntries(Object.entries(options.myDay ?? {}).map(([id, day]) => [id.toLowerCase(), day])),
    customers: { customers: structuredClone(options.customers ?? []), failing: {}, nextId: 9000 },
    messages: {
      timeline: Object.fromEntries(Object.entries(structuredClone(options.timeline ?? {})).map(([id, items]) => [id.toLowerCase(), items])),
      templates: Object.fromEntries(Object.entries(structuredClone(options.templates ?? {})).map(([id, list]) => [id.toLowerCase(), list])),
      senders: Object.fromEntries(Object.entries(options.senders ?? {}).map(([id, list]) => [id.toLowerCase(), list])),
      senderName: "Dana Example",
      timelineReads: 0,
      templateReads: [],
    },
    work: { ...emptyWork(), ...structuredClone(options.work ?? {}) },
    leads: { ...emptyLeads(), ...structuredClone(options.leads ?? {}) },
    dashboard: {
      figures: Object.fromEntries(Object.entries(structuredClone(options.dashboard ?? {})).map(([id, figures]) => [id.toLowerCase(), figures])),
      failing: options.dashboardFailing === undefined ? undefined : { ...options.dashboardFailing },
    },
    showroom: showroomState(options.showroom),
  };
  const leadRequests: LeadRequest[] = [];
  const showroomRequests: ShowroomRequest[] = [];
  const workRequests: WorkRequest[] = [];
  const sends: SendRequest[] = [];
  let messageNumber = 0;
  const requests: CrmRequest[] = [];
  const customerRequests: CustomerRequest[] = [];
  const holds = new Map<string, { arrive: () => void; released: Promise<void> }>();

  async function heldIfAsked(request: Request): Promise<void> {
    const key = `${request.method} ${new URL(request.url).pathname}`;
    const hold = holds.get(key);
    if (hold === undefined) return;
    holds.delete(key);
    hold.arrive();
    await hold.released;
  }

  const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
  const holdsLeadRead = (store: MeRooftop) => store.permissions.includes("lead.read");

  const handlers = [
    http.get("/api/crm/my-day", async ({ request }) => {
      const url = new URL(request.url);
      requests.push({ method: "GET", path: url.pathname, query: Object.fromEntries(url.searchParams) });
      await heldIfAsked(request);
      const failure = state.failing;
      if (failure !== undefined && failure.times > 0) {
        failure.times -= 1;
        return problemResponse(failure.status, failure.slug, failure.title);
      }
      if (!state.stores.some(holdsLeadRead)) return problemResponse(403, "forbidden", "Access denied.");
      const storeId = url.searchParams.get("rooftopId") ?? "";
      if (!uuid.test(storeId)) {
        return problemResponse(400, "validation-failed", "One or more validation errors occurred.", { errors: { rooftopId: ["Required: a rooftop id."] } });
      }
      const store = state.stores.find((s) => s.rooftopId.toLowerCase() === storeId.toLowerCase());
      if (store === undefined || !holdsLeadRead(store)) return problemResponse(404, "not-found", "Not found.");
      const day: MyDay = state.myDay[storeId.toLowerCase()] ?? emptyDay();
      return HttpResponse.json(day);
    }),
  ];
  // The customers' answers wait while a test holds them, as My day's do.
  handlers.push(
    ...customerHandlers(state.customers, customerRequests, { stores: () => state.stores, now: () => "2026-12-18T15:00:00Z", hold: heldIfAsked }),
    ...messageHandlers(state.messages, sends, {
      stores: () => state.stores,
      customers: state.customers,
      consentOf: (channel, point, customer) => pointConsent(state.customers, channel, point, customer),
      now: () => "2026-12-18T15:00:00Z",
      hold: heldIfAsked,
      nextId: () => crmId("e9", (messageNumber += 1)),
    }),
    ...workHandlers(state.work, workRequests, {
      stores: () => state.stores,
      customers: state.customers,
      messages: state.messages,
      now: () => "2026-12-18T15:00:00Z",
      hold: heldIfAsked,
      onLeadResponse: (leadId, at) => {
        recordFirstResponse(state.leads, leadId, at);
      },
    }),
    ...leadHandlers(state.leads, leadRequests, {
      stores: () => state.stores,
      customers: state.customers,
      messages: state.messages,
      work: state.work,
      now: () => "2026-12-18T15:00:00Z",
      hold: heldIfAsked,
    }),
    ...dashboardHandlers(state.dashboard, requests, { stores: () => state.stores, hold: heldIfAsked }),
    ...showroomHandlers(state.showroom, showroomRequests, { stores: () => state.stores, userId: () => options.userId ?? fakeMe.userId, customers: state.customers, hold: heldIfAsked }),
  );

  return {
    handlers,
    requests,
    customerRequests,
    sends,
    workRequests,
    leadRequests,
    showroomRequests,
    state,
    hold: (method, path) => {
      let arrive: () => void = () => undefined;
      let release: () => void = () => undefined;
      const arrived = new Promise<void>((resolve) => {
        arrive = resolve;
      });
      const released = new Promise<void>((resolve) => {
        release = resolve;
      });
      holds.set(`${method} ${path}`, { arrive, released });
      return { arrived, release };
    },
    dashboardReads: () => requests.filter((r) => r.path === "/api/crm/dashboard").map((r) => r.query),
    myDayReads: (storeId) =>
      requests.filter((r) => r.path === "/api/crm/my-day" && (storeId === undefined || r.query["rooftopId"]?.toLowerCase() === storeId.toLowerCase())).length,
  };
}
