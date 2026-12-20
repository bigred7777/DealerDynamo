import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { fakeMe } from "../fakeAccount";
import { problemResponse } from "../handlers";
import type { CustomersState } from "./crmCustomers";
import { timelineItem, type MessagesState } from "./crmMessages";
import type { WorkRefusal, WorkState } from "./crmWork";

/**
 * Leads and their opportunities for the CRM fake (Task 13), answering as the server does (`LeadEndpoints` with `LeadService`,
 * `OpportunityEndpoints` with `OpportunityService`): a lead outside the person's stores for the route's permission is absent (404),
 * every change needs If-Match (428 without, 412 when stale), the status table (New to Working, Bad, Lost; Working to Converted, Bad,
 * Lost; Duplicate to Working), a reason for Bad and Lost (at most 500), assigning needs `lead.assign` and someone who may hold leads at
 * the store (the work fake's people), sets the BDC agent to what is sent (none clears it), and moves the open opportunity and open tasks
 * when nobody or the previous person had them. A status change writes its note into the history; nothing else moves the opportunity.
 * The customer's own lead and opportunity rows follow every change. Every value is made up.
 */
type Schemas = components["schemas"];
type MeRooftop = Schemas["MeRooftop"];
export type LeadDetail = Schemas["LeadDetail"];
export type OpportunityDetail = Schemas["OpportunityDetail"];

export type LeadOperation = "getLead" | "changeLeadStatus" | "assignLead" | "getOpportunity" | "changeOpportunityStage";

export interface LeadsState {
  leads: LeadDetail[];
  opportunities: OpportunityDetail[];
  /** Operations whose next change finds the record changed by someone else first (only the version moves), once each. */
  staleOn: LeadOperation[];
  /** Operations whose next request answers this refusal first. */
  refuse: Partial<Record<LeadOperation, WorkRefusal>>;
  /** Operations whose next request gets no answer (a network failure), once each. */
  dropOn: LeadOperation[];
  nextVersion: number;
}

export interface LeadRequest {
  operation: LeadOperation;
  method: string;
  path: string;
  body: unknown;
  ifMatch: string | null;
}

export interface LeadHandlerOptions {
  stores: () => MeRooftop[];
  customers: CustomersState;
  messages: MessagesState;
  work: WorkState;
  now: () => string;
  hold: (request: Request) => Promise<void>;
}

const same = (a: string | null | undefined, b: string | null | undefined) => a != null && b != null && a.toLowerCase() === b.toLowerCase();
const invalid = (errors: Record<string, string>) => problemResponse(400, "validation-failed", "The request is not valid.", { errors });
const notFound = (title: string) => problemResponse(404, "not-found", title);
const forbidden = () => problemResponse(403, "forbidden", "You do not have permission to do this.");
const conflict = (slug: string, title: string) => problemResponse(409, slug, title);

/** A made-up row version in base64 (`AAAAAAAA` and a counter). */
export function leadVersion(n: number): string {
  const bytes = new Uint8Array(8);
  new DataView(bytes.buffer).setUint32(4, n);
  return btoa(String.fromCharCode(...bytes));
}

export function emptyLeads(): LeadsState {
  return { leads: [], opportunities: [], staleOn: [], refuse: {}, dropOn: [], nextVersion: 7000 };
}

const transitions: Record<string, string[]> = { New: ["Working", "Bad", "Lost"], Working: ["Converted", "Bad", "Lost"], Duplicate: ["Working"] };
const openStages = ["New", "Contacted", "AppointmentSet", "Showed", "Demo", "WriteUp"];

/** Stamps a lead's first response (an outbound call, email or text logged on it): its version moves, as `RecordFirstResponseAsync` does. */
export function recordFirstResponse(state: LeadsState, leadId: string, at: string): void {
  const lead = state.leads.find((l) => same(l.id, leadId));
  if (lead === undefined || lead.firstResponseAt !== null) return;
  lead.firstResponseAt = at;
  lead.rowVersion = leadVersion((state.nextVersion += 1));
}

export function leadHandlers(state: LeadsState, requests: LeadRequest[], options: LeadHandlerOptions): HttpHandler[] {
  const { stores, customers, messages, work, now, hold } = options;
  const storesWith = (code: string) => stores().filter((s) => s.permissions.includes(code)).map((s) => s.rooftopId.toLowerCase());
  const holds = (code: string, store: string) => storesWith(code).includes(store.toLowerCase());
  const anywhere = (code: string) => storesWith(code).length > 0;
  const lead = (id: string) => state.leads.find((l) => same(l.id, id));
  const opportunity = (id: string) => state.opportunities.find((o) => same(o.id, id));
  const newVersion = () => leadVersion((state.nextVersion += 1));
  const etag = (rowVersion: string) => ({ ETag: `"${rowVersion}"` });
  /** Who may hold leads at a store: the work fake's people there (default: the signed-in person). */
  const eligible = (userId: string, store: string) =>
    (work.people[store.toLowerCase()] ?? [{ userId: fakeMe.userId, displayName: fakeMe.displayName }]).some((p) => same(p.userId, userId));
  const nameOf = (userId: string, store: string) =>
    (work.people[store.toLowerCase()] ?? [{ userId: fakeMe.userId, displayName: fakeMe.displayName }]).find((p) => same(p.userId, userId))?.displayName ?? null;

  async function before(operation: LeadOperation, request: Request, body: unknown): Promise<Response | undefined> {
    const url = new URL(request.url);
    requests.push({ operation, method: request.method, path: url.pathname, body, ifMatch: request.headers.get("If-Match") });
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

  function precondition(operation: LeadOperation, request: Request, row: { rowVersion: string }): Response | undefined {
    const at = state.staleOn.indexOf(operation);
    if (at >= 0) {
      state.staleOn.splice(at, 1);
      row.rowVersion = newVersion();
    }
    const ifMatch = request.headers.get("If-Match");
    if (ifMatch === null) return problemResponse(428, "precondition-required", "If-Match is required.");
    if (ifMatch !== `"${row.rowVersion}"`) return problemResponse(412, "precondition-failed", "The resource was changed.");
    return undefined;
  }

  /** The customer page's own rows follow the lead and the opportunity. */
  function syncCustomer(changed: LeadDetail | undefined, changedOpportunity?: OpportunityDetail) {
    for (const customer of customers.customers) {
      if (changed !== undefined) {
        const row = customer.leads.find((l) => same(l.id, changed.id));
        if (row !== undefined) {
          row.status = changed.status;
          row.assignedUserId = changed.assignedUserId;
          row.assignedUserDisplayName = changed.assignedUserDisplayName;
        }
      }
      if (changedOpportunity !== undefined) {
        const row = customer.opportunities.find((o) => same(o.id, changedOpportunity.id));
        if (row !== undefined) {
          row.stage = changedOpportunity.stage;
          row.salespersonId = changedOpportunity.salespersonId;
        }
      }
    }
  }

  return [
    http.get("/api/leads/:id", async ({ request, params }) => {
      const early = await before("getLead", request, undefined);
      if (early !== undefined) return early;
      const found = lead(String(params["id"]));
      if (found === undefined || !holds("lead.read", found.rooftopId)) return notFound("The lead was not found.");
      return HttpResponse.json(found, { headers: etag(found.rowVersion) });
    }),

    http.post("/api/leads/:id/status", async ({ request, params }) => {
      const body = (await request.json()) as Schemas["LeadStatusRequest"];
      const early = await before("changeLeadStatus", request, body);
      if (early !== undefined) return early;
      if (!anywhere("lead.write")) return forbidden();
      const found = lead(String(params["id"]));
      if (found === undefined || !holds("lead.write", found.rooftopId)) return notFound("The lead was not found.");
      const failed = precondition("changeLeadStatus", request, found);
      if (failed !== undefined) return failed;
      const to = body.status ?? "";
      const reason = body.reason?.trim() ?? "";
      if ((to === "Bad" || to === "Lost") && reason === "") return invalid({ reason: `A reason is required to mark a lead ${to}.` });
      if (reason.length > 500) return invalid({ reason: "At most 500 characters." });
      if (!(transitions[found.status] ?? []).includes(to)) return conflict("invalid-transition", "That change is not allowed from the current state.");
      const from = found.status;
      found.status = to as LeadDetail["status"];
      found.rowVersion = newVersion();
      const list = (messages.timeline[found.customerId.toLowerCase()] ??= []);
      list.unshift(
        timelineItem({
          type: "Activity",
          id: `00000000-0000-4000-8e7a-${String(state.nextVersion).padStart(12, "0")}`,
          at: now(),
          kind: "Note",
          body: reason === "" ? `Status changed from ${from} to ${to}.` : `Status changed from ${from} to ${to}: ${reason}`,
          leadId: found.id,
          userId: fakeMe.userId,
          userDisplayName: fakeMe.displayName,
        }),
      );
      syncCustomer(found);
      return new HttpResponse(null, { status: 204, headers: etag(found.rowVersion) });
    }),

    http.post("/api/leads/:id/assign", async ({ request, params }) => {
      const body = (await request.json()) as Schemas["LeadAssignRequest"];
      const early = await before("assignLead", request, body);
      if (early !== undefined) return early;
      if (!anywhere("lead.assign")) return forbidden();
      const found = lead(String(params["id"]));
      if (found === undefined || !holds("lead.assign", found.rooftopId)) return notFound("The lead was not found.");
      const failed = precondition("assignLead", request, found);
      if (failed !== undefined) return failed;
      if (body.userId == null) return invalid({ userId: "Required." });
      const errors: Record<string, string> = {};
      if (!eligible(body.userId, found.rooftopId)) errors["userId"] = "The user must be active and hold lead.write at the lead's rooftop.";
      if (body.bdcUserId != null && !eligible(body.bdcUserId, found.rooftopId)) errors["bdcUserId"] = "The user must be active and hold lead.write at the lead's rooftop.";
      if (Object.keys(errors).length > 0) return invalid(errors);
      const previous = found.assignedUserId;
      let moved = false;
      if (!same(previous, body.userId)) {
        for (const o of state.opportunities.filter((x) => same(x.leadId, found.id) && openStages.includes(x.stage))) {
          if (o.salespersonId === null || same(o.salespersonId, previous)) {
            o.salespersonId = body.userId;
            o.rowVersion = newVersion();
            moved = true;
            syncCustomer(undefined, o);
          }
        }
        for (const t of work.tasks.filter((x) => same(x.leadId, found.id) && x.status === "Open")) {
          if (t.assignedUserId === null || same(t.assignedUserId, previous)) t.assignedUserId = body.userId;
        }
      }
      found.assignedUserId = body.userId;
      found.assignedUserDisplayName = nameOf(body.userId, found.rooftopId);
      // As the server: the BDC agent is what was sent, so a body without one clears it.
      found.bdcUserId = body.bdcUserId ?? null;
      found.rowVersion = newVersion();
      syncCustomer(found);
      return HttpResponse.json({ opportunityMoved: moved }, { headers: etag(found.rowVersion) });
    }),

    http.get("/api/opportunities/:id", async ({ request, params }) => {
      const early = await before("getOpportunity", request, undefined);
      if (early !== undefined) return early;
      const found = opportunity(String(params["id"]));
      if (found === undefined || !holds("lead.read", found.rooftopId)) return notFound("The opportunity was not found.");
      return HttpResponse.json(found, { headers: etag(found.rowVersion) });
    }),

    http.post("/api/opportunities/:id/stage", async ({ request, params }) => {
      const body = (await request.json()) as Schemas["OpportunityStageRequest"];
      const early = await before("changeOpportunityStage", request, body);
      if (early !== undefined) return early;
      if (!anywhere("lead.write")) return forbidden();
      const found = opportunity(String(params["id"]));
      if (found === undefined || !holds("lead.write", found.rooftopId)) return notFound("The opportunity was not found.");
      const failed = precondition("changeOpportunityStage", request, found);
      if (failed !== undefined) return failed;
      const to = body.stage ?? "";
      if (to === "Sold") return conflict("sold-via-deal-booking", "Sold is set by booking a deal.");
      const from = found.stage;
      if (from === "Lost") {
        if (to !== "Contacted") return conflict("invalid-transition", "That change is not allowed from the current state.");
        if (!holds("lead.assign", found.rooftopId)) return forbidden();
        found.lostReason = null;
        found.closedAt = null;
      } else if (from === "Sold") {
        return conflict("invalid-transition", "That change is not allowed from the current state.");
      } else if (to === "Lost") {
        const reason = body.lostReason?.trim() ?? "";
        if (reason === "") return invalid({ lostReason: "A reason is required to mark an opportunity Lost." });
        if (reason.length > 200) return invalid({ lostReason: "At most 200 characters." });
        found.lostReason = reason;
        found.closedAt = now();
      } else if (!(openStages.includes(to) && openStages.indexOf(to) > openStages.indexOf(from))) {
        return conflict("invalid-transition", "That change is not allowed from the current state.");
      }
      found.stage = to as OpportunityDetail["stage"];
      found.rowVersion = newVersion();
      syncCustomer(undefined, found);
      return new HttpResponse(null, { status: 204, headers: etag(found.rowVersion) });
    }),
  ];
}
