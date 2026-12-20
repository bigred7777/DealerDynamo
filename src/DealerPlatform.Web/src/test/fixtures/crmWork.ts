import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { fakeMe } from "../fakeAccount";
import { problemResponse } from "../handlers";
import type { CustomersState } from "./crmCustomers";
import { timelineItem, type MessagesState } from "./crmMessages";

/**
 * Logging, tasks, appointments and the people who can be given work, for the CRM fake (Task 12), answering as the server does
 * (`ActivityEndpoints`, `TaskEndpoints` with `TaskService`, `AppointmentEndpoints` with `AppointmentService`, `listAssignablePeople`):
 * the same permission at the same store for each write, a record outside the person's stores absent (404), If-Match on every change
 * (428 without, 412 when stale), task visibility (your own; everyone's where you hold `lead.assign`), appointment rows only at
 * `lead.read` stores, the status table, overlap for the person's other appointments at any store. Every value is made up.
 */
type Schemas = components["schemas"];
type MeRooftop = Schemas["MeRooftop"];
type TaskItem = Schemas["TaskItem"];
type AppointmentItem = Schemas["AppointmentItem"];
type AssignablePerson = Schemas["AssignablePerson"];

/** The operations the work fake answers, by the document's operation ids. */
export type WorkOperation =
  | "logActivity"
  | "listTasks"
  | "getTask"
  | "createTask"
  | "completeTask"
  | "cancelTask"
  | "assignTask"
  | "listAppointments"
  | "getAppointment"
  | "createAppointment"
  | "updateAppointment"
  | "changeAppointmentStatus"
  | "listAssignablePeople";

export interface WorkRefusal {
  status: number;
  slug: string;
  title?: string | undefined;
  extensions?: Record<string, unknown> | undefined;
  /** How many requests it answers (default 1). */
  times?: number | undefined;
  /** A plain text body, not a problem document (a gateway's answer). */
  raw?: boolean | undefined;
}

export interface WorkState {
  tasks: TaskItem[];
  appointments: AppointmentItem[];
  /** The people who can be given work at a store (by lower-case store id); default: the signed-in person. */
  people: Record<string, AssignablePerson[]>;
  /** People who hold `lead.write` but no longer `appointment.write` (refused as an appointment's person: 400 userId). */
  notForAppointments: string[];
  /**
   * Operations whose next change finds the record changed by someone else first: the row's version moves before the request is
   * checked, so it answers 412 and a Reload reads the new version. Each entry is used once.
   */
  staleOn: WorkOperation[];
  /** Operations whose next request answers this refusal first. */
  refuse: Partial<Record<WorkOperation, WorkRefusal>>;
  /** Operations whose next request gets no answer (a network failure), once each. */
  dropOn: WorkOperation[];
  /** Reads per operation, for "nothing was read" checks. */
  reads: Partial<Record<WorkOperation, number>>;
  nextId: number;
  nextVersion: number;
}

/** One request the work fake answered: no customer data is checked through this but what the test itself typed. */
export interface WorkRequest {
  operation: WorkOperation;
  method: string;
  path: string;
  query: Record<string, string>;
  body: unknown;
  ifMatch: string | null;
}

export interface WorkHandlerOptions {
  stores: () => MeRooftop[];
  customers: CustomersState;
  messages: MessagesState;
  now: () => string;
  hold: (request: Request) => Promise<void>;
  /** An outbound call, email or text logged on a lead: the lead fake records its first response (Task 13). */
  onLeadResponse?: ((leadId: string, at: string) => void) | undefined;
}

const same = (a: string | null | undefined, b: string | null | undefined) => a != null && b != null && a.toLowerCase() === b.toLowerCase();
const invalid = (errors: Record<string, string>) => problemResponse(400, "validation-failed", "The request is not valid.", { errors });
const notFound = (title = "Not found.") => problemResponse(404, "not-found", title);
const forbidden = () => problemResponse(403, "forbidden", "You do not have permission to do this.");

/** A made-up row version in base64 (`AAAAAAAA` and a counter). */
function version(n: number): string {
  const bytes = new Uint8Array(8);
  new DataView(bytes.buffer).setUint32(4, n);
  return btoa(String.fromCharCode(...bytes));
}

export function emptyWork(): WorkState {
  return { tasks: [], appointments: [], people: {}, notForAppointments: [], staleOn: [], refuse: {}, dropOn: [], reads: {}, nextId: 1, nextVersion: 5000 };
}

export function workHandlers(state: WorkState, requests: WorkRequest[], options: WorkHandlerOptions): HttpHandler[] {
  const { stores, customers, messages, now, hold } = options;
  const me = fakeMe.userId;
  const storesWith = (code: string) => stores().filter((s) => s.permissions.includes(code)).map((s) => s.rooftopId.toLowerCase());
  const holds = (code: string, store: string) => storesWith(code).includes(store.toLowerCase());
  const anywhere = (code: string) => storesWith(code).length > 0;
  const customer = (id: string | null | undefined) => customers.customers.find((c) => same(c.id, id));
  const leadOf = (id: string) => {
    for (const c of customers.customers) {
      const lead = c.leads.find((l) => same(l.id, id));
      if (lead !== undefined) return { lead, customerId: c.id };
    }
    return undefined;
  };
  const opportunityOf = (id: string) => {
    for (const c of customers.customers) {
      const opportunity = c.opportunities.find((o) => same(o.id, id));
      if (opportunity !== undefined) return { opportunity, customerId: c.id };
    }
    return undefined;
  };
  const newId = (group: string) => `00000000-0000-4000-8${group.padStart(3, "0")}-${(state.nextId++).toString(16).padStart(12, "0")}`;
  const newVersion = () => version((state.nextVersion += 1));
  const etag = (rowVersion: string) => ({ ETag: `"${rowVersion}"` });

  /** Records the request and answers a refusal, a drop or a stale version first, as the test asked. */
  async function before(operation: WorkOperation, request: Request, body: unknown): Promise<Response | undefined> {
    const url = new URL(request.url);
    requests.push({ operation, method: request.method, path: url.pathname, query: Object.fromEntries(url.searchParams), body, ifMatch: request.headers.get("If-Match") });
    state.reads[operation] = (state.reads[operation] ?? 0) + 1;
    await hold(request);
    const drop = state.dropOn.indexOf(operation);
    if (drop >= 0) {
      state.dropOn.splice(drop, 1);
      return HttpResponse.error();
    }
    const refusal = state.refuse[operation];
    if (refusal !== undefined && (refusal.times ?? 1) > 0) {
      refusal.times = (refusal.times ?? 1) - 1;
      if (refusal.times === 0) Reflect.deleteProperty(state.refuse, operation);
      if (refusal.raw === true) return new HttpResponse("Bad gateway", { status: refusal.status, headers: { "Content-Type": "text/plain" } });
      return problemResponse(refusal.status, refusal.slug, refusal.title ?? "Refused.", refusal.extensions);
    }
    return undefined;
  }

  /** "Someone else changed it first": the row's version moves when the operation is in `staleOn` (once). */
  function changedBySomeoneElse(operation: WorkOperation, row: { rowVersion: string }) {
    const at = state.staleOn.indexOf(operation);
    if (at < 0) return;
    state.staleOn.splice(at, 1);
    row.rowVersion = newVersion();
  }

  /** 428 without If-Match, 412 when it is not the row's version (quoted, as the API wants it). */
  function precondition(request: Request, row: { rowVersion: string }): Response | undefined {
    const ifMatch = request.headers.get("If-Match");
    if (ifMatch === null) return problemResponse(428, "precondition-required", "If-Match is required.");
    if (ifMatch !== `"${row.rowVersion}"`) return problemResponse(412, "precondition-failed", "The resource was changed.");
    return undefined;
  }

  // Tasks (TaskService): a task's stores are its lead's and opportunity's; none for a task on the customer alone.
  const taskStores = (task: TaskItem): string[] | undefined => {
    const found: string[] = [];
    if (task.leadId !== null) {
      const lead = leadOf(task.leadId);
      if (lead === undefined) return undefined;
      found.push(lead.lead.rooftopId);
    }
    if (task.opportunityId !== null) {
      const opportunity = opportunityOf(task.opportunityId);
      if (opportunity === undefined) return undefined;
      found.push(opportunity.opportunity.rooftopId);
    }
    return found;
  };
  const visibleTask = (task: TaskItem) => {
    const found = taskStores(task);
    if (found === undefined) return false;
    const own = same(task.assignedUserId, me);
    if (found.length === 0) return own || anywhere("lead.assign");
    return found.every((store) => (own && holds("lead.read", store)) || holds("lead.assign", store));
  };
  const findTask = (id: string) => state.tasks.find((t) => same(t.id, id));

  /** Complete and cancel: the server's order (scope, ownership, If-Match, Open). */
  function changeTask(operation: "completeTask" | "cancelTask", request: Request, id: string, outcome: string | undefined): Response {
    const task = findTask(id);
    const found = task === undefined ? undefined : taskStores(task);
    if (task === undefined || found === undefined) return notFound("The task was not found.");
    const own = same(task.assignedUserId, me);
    if (found.length > 0) {
      if (!found.every((s) => holds("lead.write", s))) return notFound("The task was not found.");
      if (!own && !found.every((s) => holds("lead.assign", s))) return forbidden();
    } else if (!own && !anywhere("lead.assign")) {
      return notFound("The task was not found.");
    }
    changedBySomeoneElse(operation, task);
    const refused = precondition(request, task);
    if (refused !== undefined) return refused;
    if (task.status !== "Open") return problemResponse(409, "invalid-transition", "That change is not allowed from the current state.");
    if (outcome !== undefined && outcome.trim().length > 200) return invalid({ outcome: "At most 200 characters." });
    task.status = operation === "completeTask" ? "Completed" : "Cancelled";
    task.rowVersion = newVersion();
    if (operation === "completeTask") {
      task.completedAt = now();
      const customerId = task.customerId ?? (task.leadId === null ? undefined : leadOf(task.leadId)?.customerId);
      if (customerId != null) {
        const row = timelineItem({
          type: "Activity",
          id: newId("e7"),
          at: now(),
          kind: "TaskCompleted",
          outcome: outcome?.trim() === "" ? null : (outcome?.trim() ?? null),
          body: `Task completed: ${task.title}`,
          leadId: task.leadId,
          userId: me,
          userDisplayName: fakeMe.displayName,
        });
        (messages.timeline[customerId.toLowerCase()] ??= []).unshift(row);
      }
    }
    return new HttpResponse(null, { status: 204, headers: etag(task.rowVersion) });
  }

  // Appointments (AppointmentService).
  const findAppointment = (id: string) => state.appointments.find((a) => same(a.id, id));
  const peopleAt = (store: string): AssignablePerson[] => state.people[store.toLowerCase()] ?? [{ userId: me, displayName: fakeMe.displayName }];
  const nameOf = (userId: string | null) => (userId === null ? null : (Object.values(state.people).flat().find((p) => same(p.userId, userId))?.displayName ?? (same(userId, me) ? fakeMe.displayName : null)));
  const eligibleForAppointments = (userId: string, store: string) =>
    peopleAt(store).some((p) => same(p.userId, userId)) && !state.notForAppointments.some((id) => same(id, userId));
  const overlaps = (userId: string, start: string, end: string, except?: string) =>
    state.appointments.some(
      (a) => same(a.userId, userId) && a.status !== "Cancelled" && !same(a.id, except) && Date.parse(a.scheduledStart) < Date.parse(end) && Date.parse(a.scheduledEnd) > Date.parse(start),
    );
  const validTimes = (start: string, end: string, notes: string | null): Record<string, string> => {
    const errors: Record<string, string> = {};
    const length = Date.parse(end) - Date.parse(start);
    if (!(length > 0)) errors["scheduledEnd"] = "Must be after scheduledStart.";
    else if (length > 8 * 3_600_000) errors["scheduledEnd"] = "An appointment is at most 8 hours long.";
    if ((notes?.length ?? 0) > 500) errors["notes"] = "At most 500 characters.";
    return errors;
  };
  const live = (status: AppointmentItem["status"]) => status === "Scheduled" || status === "Confirmed";
  const allowed: Record<string, readonly string[]> = { Scheduled: ["Confirmed", "Cancelled", "Showed", "NoShow"], Confirmed: ["Cancelled", "Showed", "NoShow"] };
  /** A reminder 24 hours before the start, when that is still ahead (the server's default). */
  const reminderFor = (start: string) => {
    const due = Date.parse(start) - 24 * 3_600_000;
    return due > Date.parse(now()) ? new Date(due).toISOString() : null;
  };

  return [
    http.post("/api/activities", async ({ request }) => {
      const body = (await request.json()) as Schemas["ActivityRequest"];
      const early = await before("logActivity", request, body);
      if (early !== undefined) return early;
      const errors: Record<string, string> = {};
      if (body.kind == null || !["Call", "Email", "Sms", "Note", "Visit"].includes(body.kind)) errors["kind"] = "Must be Call, Email, Sms, Note or Visit.";
      if (body.customerId == null && body.leadId == null) errors["customerId"] = "Link the activity to a customer, lead or opportunity.";
      if ((body.outcome?.length ?? 0) > 200) errors["outcome"] = "At most 200 characters.";
      if ((body.body?.length ?? 0) > 10_000) errors["body"] = "At most 10000 characters.";
      if (body.durationSeconds != null && (body.durationSeconds < 0 || body.durationSeconds > 86_400)) errors["durationSeconds"] = "Must be between 0 and 86400.";
      const at = body.occurredAt ?? now();
      if (Date.parse(at) > Date.parse(now()) + 5 * 60_000) errors["occurredAt"] = "Must not be more than 5 minutes in the future.";
      if (Object.keys(errors).length > 0) return invalid(errors);
      let customerId = body.customerId ?? undefined;
      if (body.leadId != null) {
        if (!anywhere("lead.write")) return forbidden();
        const found = leadOf(body.leadId);
        if (found === undefined || !holds("lead.write", found.lead.rooftopId)) return notFound("The customer, lead or opportunity was not found.");
        if (customerId !== undefined && !same(customerId, found.customerId)) return invalid({ customerId: "The lead belongs to a different customer." });
        customerId = found.customerId;
      } else {
        if (!anywhere("customer.write")) return forbidden();
        if (customer(customerId) === undefined) return notFound("The customer, lead or opportunity was not found.");
      }
      const id = newId("e8");
      const row = timelineItem({
        type: "Activity",
        id,
        at,
        kind: body.kind ?? null,
        direction: body.direction ?? null,
        outcome: body.outcome?.trim() ?? null,
        durationSeconds: body.durationSeconds ?? null,
        body: body.body ?? null,
        leadId: body.leadId ?? null,
        userId: me,
        userDisplayName: fakeMe.displayName,
      });
      const list = (messages.timeline[(customerId ?? "").toLowerCase()] ??= []);
      const index = list.findIndex((item) => Date.parse(item.at) < Date.parse(at));
      list.splice(index < 0 ? list.length : index, 0, row);
      // As ActivityService: an outbound call, email or text on a lead records its first response (the lead's version moves).
      if (body.leadId != null && body.direction === "Outbound" && ["Call", "Email", "Sms"].includes(body.kind ?? "")) options.onLeadResponse?.(body.leadId, at);
      return HttpResponse.json({ id }, { status: 201 });
    }),

    http.get("/api/crm/assignable-people", async ({ request }) => {
      const early = await before("listAssignablePeople", request, undefined);
      if (early !== undefined) return early;
      if (!anywhere("lead.read")) return forbidden();
      const store = new URL(request.url).searchParams.get("rooftopId") ?? "";
      if (store === "") return invalid({ rooftopId: "Required: a rooftop id." });
      if (!holds("lead.read", store)) return notFound();
      return HttpResponse.json(peopleAt(store));
    }),

    http.get("/api/tasks", async ({ request }) => {
      const early = await before("listTasks", request, undefined);
      if (early !== undefined) return early;
      if (!anywhere("lead.read")) return forbidden();
      const query = new URL(request.url).searchParams;
      const status = query.get("status");
      const customerId = query.get("customerId");
      const leadId = query.get("leadId");
      const assignedTo = query.get("assignedTo");
      const dueBefore = query.get("dueBefore");
      const page = Number(query.get("page") ?? "1");
      const pageSize = Number(query.get("pageSize") ?? "25");
      if (pageSize < 1 || pageSize > 100) return invalid({ pageSize: "Must be between 1 and 100." });
      if (status !== null && !["Open", "Completed", "Cancelled"].includes(status)) return invalid({ status: "Must be one of Open, Completed, Cancelled." });
      // As TaskEndpoints.ListAsync: no assignedTo with a customer or lead filter is everyone the caller may see; otherwise the caller.
      let assignee: string | null = assignedTo === null && (customerId !== null || leadId !== null) ? null : me;
      if (assignedTo !== null && assignedTo.toLowerCase() !== "me") {
        if (!/^[0-9a-f-]{36}$/i.test(assignedTo)) return invalid({ assignedTo: "Must be me or a user id." });
        assignee = assignedTo;
      }
      if (assignee !== null && !same(assignee, me) && !anywhere("lead.assign")) return forbidden();
      const rows = state.tasks
        .filter(visibleTask)
        .filter((t) => assignee === null || same(t.assignedUserId, assignee))
        .filter((t) => status === null || t.status === status)
        .filter((t) => dueBefore === null || (t.dueAt !== null && Date.parse(t.dueAt) < Date.parse(dueBefore)))
        .filter((t) => customerId === null || same(t.customerId, customerId))
        .filter((t) => leadId === null || same(t.leadId, leadId))
        .sort((a, b) => (a.dueAt === null ? 1 : 0) - (b.dueAt === null ? 1 : 0) || (a.dueAt ?? "").localeCompare(b.dueAt ?? ""));
      return HttpResponse.json({ items: rows.slice((page - 1) * pageSize, page * pageSize), page, pageSize, total: rows.length });
    }),

    http.get("/api/tasks/:id", async ({ request, params }) => {
      const early = await before("getTask", request, undefined);
      if (early !== undefined) return early;
      const task = findTask(String(params["id"]));
      if (task === undefined || !visibleTask(task)) return notFound("The task was not found.");
      return HttpResponse.json(task, { headers: etag(task.rowVersion) });
    }),

    http.post("/api/tasks", async ({ request }) => {
      const body = (await request.json()) as Schemas["TaskRequest"];
      const early = await before("createTask", request, body);
      if (early !== undefined) return early;
      if (!anywhere("lead.write")) return forbidden();
      const errors: Record<string, string> = {};
      if (body.type == null || !["Call", "Email", "Sms", "Visit", "Other"].includes(body.type)) errors["type"] = "Must be one of Call, Email, Sms, Visit, Other.";
      if (body.priority == null || !["Low", "Normal", "High"].includes(body.priority)) errors["priority"] = "Must be one of Low, Normal, High.";
      const title = body.title?.trim() ?? "";
      if (title === "" || title.length > 200) errors["title"] = "Required, at most 200 characters.";
      if (body.customerId == null && body.leadId == null && body.opportunityId == null) errors["customerId"] = "Link the task to a customer, lead or opportunity.";
      if (Object.keys(errors).length > 0) return invalid(errors);
      let customerId = body.customerId ?? null;
      const linkStores: string[] = [];
      if (body.leadId != null) {
        const found = leadOf(body.leadId);
        if (found === undefined || !holds("lead.write", found.lead.rooftopId)) return notFound("The customer, lead or opportunity was not found.");
        if (customerId !== null && !same(customerId, found.customerId)) return invalid({ customerId: "The lead belongs to a different customer." });
        customerId = found.customerId;
        linkStores.push(found.lead.rooftopId);
      } else if (customer(customerId) === undefined) {
        return notFound("The customer, lead or opportunity was not found.");
      }
      const assignee = body.assignedUserId ?? me;
      if (!same(assignee, me)) {
        if (linkStores.length > 0 ? !linkStores.every((s) => holds("lead.assign", s)) : !anywhere("lead.assign")) return forbidden();
        const eligible = (linkStores.length > 0 ? linkStores : storesWith("lead.assign")).some((s) => peopleAt(s).some((p) => same(p.userId, assignee)));
        if (!eligible) return invalid({ assignedUserId: "The user must be active and hold lead.write at the task's rooftop." });
      }
      const task: TaskItem = {
        id: newId("7b"),
        title,
        type: body.type as TaskItem["type"],
        priority: body.priority as TaskItem["priority"],
        status: "Open",
        dueAt: body.dueAt ?? null,
        completedAt: null,
        assignedUserId: assignee,
        customerId,
        leadId: body.leadId ?? null,
        opportunityId: null,
        rowVersion: newVersion(),
        customerDisplayName: null,
        assignedUserDisplayName: nameOf(assignee),
      };
      state.tasks.push(task);
      return HttpResponse.json({ id: task.id }, { status: 201, headers: etag(task.rowVersion) });
    }),

    http.post("/api/tasks/:id/complete", async ({ request, params }) => {
      const body = (await request.json().catch(() => ({}))) as Schemas["TaskCompleteRequest"] | null;
      const early = await before("completeTask", request, body);
      if (early !== undefined) return early;
      return changeTask("completeTask", request, String(params["id"]), body?.outcome ?? undefined);
    }),

    http.post("/api/tasks/:id/cancel", async ({ request, params }) => {
      const early = await before("cancelTask", request, undefined);
      if (early !== undefined) return early;
      return changeTask("cancelTask", request, String(params["id"]), undefined);
    }),

    http.post("/api/tasks/:id/assign", async ({ request, params }) => {
      const body = (await request.json().catch(() => ({}))) as { userId?: string | null } | null;
      const early = await before("assignTask", request, body);
      if (early !== undefined) return early;
      if (!anywhere("lead.assign")) return forbidden();
      // TaskService.AssignAsync: scope (lead.assign at every store of the task; any store for a customer-only task), If-Match, Open, target.
      const task = findTask(String(params["id"]));
      const found = task === undefined ? undefined : taskStores(task);
      if (task === undefined || found === undefined || !found.every((s) => holds("lead.assign", s)) || (found.length === 0 && !anywhere("lead.assign"))) {
        return notFound("The task was not found.");
      }
      changedBySomeoneElse("assignTask", task);
      const refused = precondition(request, task);
      if (refused !== undefined) return refused;
      if (task.status !== "Open") return problemResponse(409, "invalid-transition", "That change is not allowed from the current state.");
      const userId = body?.userId ?? null;
      if (userId === null) return invalid({ userId: "Required." });
      const takes = (store: string) => peopleAt(store).some((p) => same(p.userId, userId));
      // The task's stores; a customer-only task: any store where the caller holds lead.assign.
      const ok = found.length > 0 ? found.every(takes) : storesWith("lead.assign").some(takes);
      if (!ok) return invalid({ userId: "The user must be active and hold lead.write at the task's rooftop." });
      task.assignedUserId = userId;
      task.assignedUserDisplayName = nameOf(userId);
      task.rowVersion = newVersion();
      return new HttpResponse(null, { status: 204, headers: etag(task.rowVersion) });
    }),

    http.get("/api/appointments", async ({ request }) => {
      const early = await before("listAppointments", request, undefined);
      if (early !== undefined) return early;
      if (!anywhere("lead.read")) return forbidden();
      const query = new URL(request.url).searchParams;
      const store = query.get("rooftopId");
      if (store !== null && !holds("lead.read", store)) return notFound();
      const customerId = query.get("customerId");
      const userId = query.get("userId");
      const from = query.get("from");
      const to = query.get("to");
      const page = Number(query.get("page") ?? "1");
      const pageSize = Number(query.get("pageSize") ?? "25");
      if (pageSize < 1 || pageSize > 100) return invalid({ pageSize: "Must be between 1 and 100." });
      const rows = state.appointments
        .filter((a) => holds("lead.read", a.rooftopId))
        .filter((a) => store === null || same(a.rooftopId, store))
        .filter((a) => customerId === null || same(a.customerId, customerId))
        .filter((a) => userId === null || same(a.userId, userId))
        .filter((a) => from === null || Date.parse(a.scheduledStart) >= Date.parse(from))
        .filter((a) => to === null || Date.parse(a.scheduledStart) < Date.parse(to))
        .sort((a, b) => Date.parse(a.scheduledStart) - Date.parse(b.scheduledStart) || a.id.localeCompare(b.id));
      return HttpResponse.json({ items: rows.slice((page - 1) * pageSize, page * pageSize), page, pageSize, total: rows.length });
    }),

    http.get("/api/appointments/:id", async ({ request, params }) => {
      const early = await before("getAppointment", request, undefined);
      if (early !== undefined) return early;
      const row = findAppointment(String(params["id"]));
      if (row === undefined || !holds("lead.read", row.rooftopId)) return notFound("The appointment was not found.");
      return HttpResponse.json(row, { headers: etag(row.rowVersion) });
    }),

    http.post("/api/appointments", async ({ request }) => {
      const body = (await request.json()) as Schemas["AppointmentCreateRequest"];
      const early = await before("createAppointment", request, body);
      if (early !== undefined) return early;
      if (!anywhere("appointment.write")) return forbidden();
      if (body.rooftopId == null) return invalid({ rooftopId: "Required." });
      if (!holds("appointment.write", body.rooftopId)) return notFound("The rooftop was not found.");
      const errors: Record<string, string> = {};
      if (body.customerId == null) errors["customerId"] = "Required.";
      if (body.type == null) errors["type"] = "Must be one of Sales, Service, Delivery.";
      if (body.scheduledStart == null) errors["scheduledStart"] = "Required.";
      if (body.scheduledEnd == null) errors["scheduledEnd"] = "Required.";
      if (Object.keys(errors).length > 0) return invalid(errors);
      if (body.allowOverlap === true && !holds("lead.assign", body.rooftopId)) {
        return problemResponse(403, "forbidden", "You do not have permission to do this.", { detail: "Booking over another appointment needs lead.assign at the rooftop." });
      }
      const start = body.scheduledStart ?? "";
      const end = body.scheduledEnd ?? "";
      const notes = body.notes == null || body.notes.trim() === "" ? null : body.notes.trim();
      const timeErrors = validTimes(start, end, notes);
      if (Object.keys(timeErrors).length > 0) return invalid(timeErrors);
      if (customer(body.customerId) === undefined) return notFound("The customer was not found.");
      if (body.userId != null) {
        if (!eligibleForAppointments(body.userId, body.rooftopId)) return invalid({ userId: "The user must be active and hold appointment.write at the rooftop." });
        if (body.allowOverlap !== true && overlaps(body.userId, start, end)) {
          return problemResponse(409, "overlap", "The user already has an appointment at that time.");
        }
      }
      const row: AppointmentItem = {
        id: newId("ab"),
        rooftopId: body.rooftopId,
        customerId: body.customerId ?? "",
        type: body.type as AppointmentItem["type"],
        scheduledStart: new Date(start).toISOString(),
        scheduledEnd: new Date(end).toISOString(),
        userId: body.userId ?? null,
        status: "Scheduled",
        notes,
        reminderDueAt: reminderFor(start),
        reminderSentAt: null,
        rowVersion: newVersion(),
        customerDisplayName: null,
        userDisplayName: nameOf(body.userId ?? null),
      };
      state.appointments.push(row);
      return HttpResponse.json({ id: row.id }, { status: 201, headers: etag(row.rowVersion) });
    }),

    http.patch("/api/appointments/:id", async ({ request, params }) => {
      const body = (await request.json()) as Schemas["AppointmentPatchRequest"];
      const early = await before("updateAppointment", request, body);
      if (early !== undefined) return early;
      const row = findAppointment(String(params["id"]));
      if (row === undefined || !holds("appointment.write", row.rooftopId)) return notFound("The appointment was not found.");
      if (body.allowOverlap === true && !holds("lead.assign", row.rooftopId)) return forbidden();
      changedBySomeoneElse("updateAppointment", row);
      const refused = precondition(request, row);
      if (refused !== undefined) return refused;
      if (!live(row.status)) return problemResponse(409, "invalid-status", "The appointment can no longer be changed.");
      const start = body.scheduledStart ?? row.scheduledStart;
      const end = body.scheduledEnd ?? row.scheduledEnd;
      const notes = body.notes == null ? row.notes : body.notes.trim() === "" ? null : body.notes.trim();
      const errors = validTimes(start, end, notes);
      const userId = body.userId ?? row.userId;
      if (userId !== null && !eligibleForAppointments(userId, row.rooftopId)) errors["userId"] = "The user must be active and hold appointment.write at the rooftop.";
      if (Object.keys(errors).length > 0) return invalid(errors);
      if (userId !== null && body.allowOverlap !== true && overlaps(userId, start, end, row.id)) {
        return problemResponse(409, "overlap", "The user already has an appointment at that time.");
      }
      const moved = new Date(start).toISOString() !== row.scheduledStart;
      row.scheduledStart = new Date(start).toISOString();
      row.scheduledEnd = new Date(end).toISOString();
      row.userId = userId;
      row.userDisplayName = nameOf(userId);
      row.notes = notes;
      if (moved) {
        row.reminderSentAt = null;
        row.reminderDueAt = reminderFor(row.scheduledStart);
      }
      row.rowVersion = newVersion();
      return new HttpResponse(null, { status: 204, headers: etag(row.rowVersion) });
    }),

    http.post("/api/appointments/:id/status", async ({ request, params }) => {
      const body = (await request.json()) as Schemas["AppointmentStatusRequest"];
      const early = await before("changeAppointmentStatus", request, body);
      if (early !== undefined) return early;
      const row = findAppointment(String(params["id"]));
      if (row === undefined || !holds("appointment.write", row.rooftopId)) return notFound("The appointment was not found.");
      changedBySomeoneElse("changeAppointmentStatus", row);
      const refused = precondition(request, row);
      if (refused !== undefined) return refused;
      const to = body.status ?? "";
      if (!(allowed[row.status] ?? []).includes(to)) return problemResponse(409, "invalid-transition", "That change is not allowed from the current state.");
      row.status = to as AppointmentItem["status"];
      if (!live(row.status)) row.reminderDueAt = null;
      row.rowVersion = newVersion();
      return new HttpResponse(null, { status: 204, headers: etag(row.rowVersion) });
    }),
  ];
}
