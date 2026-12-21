import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { fakeMe } from "../fakeAccount";
import { problemResponse } from "../handlers";
import { customer360, customerIdOf, normalizeEmail, normalizePhone, type CustomersState } from "./crmCustomers";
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

export type LeadOperation =
  | "getLead"
  | "changeLeadStatus"
  | "assignLead"
  | "getOpportunity"
  | "changeOpportunityStage"
  | "listLeads"
  | "createLead"
  | "listLeadSources";
export type LeadSourceOption = Schemas["LeadSourceOption"];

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
  /** The dealership's live lead sources (Task 14), listed by name, at most 500 as the server does. */
  sources: LeadSourceOption[];
  /** The key that protects people's names cannot be reached: every person named in a list row reads "Name unavailable". */
  namesUnavailable: boolean;
  /** The number the next created lead (and a new customer) is made from. */
  nextLead: number;
  /** The next lead is created, but its answer is this refusal, or none at all (`network`): an outcome the screen cannot tell. Once. */
  failAfterCreate?: (WorkRefusal & { network?: boolean | undefined }) | undefined;
}

export interface LeadRequest {
  operation: LeadOperation;
  method: string;
  path: string;
  body: unknown;
  ifMatch: string | null;
  /** The query string's values (store ids and filters only). */
  query: Record<string, string>;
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

/**
 * Lead `n` at Example Motors as the list and the lead page read it: New, Sales, from "Example Cars Online", assigned to the signed-in
 * person, received `n` hours before the tests' clock (10:00 AM Eastern on 18 Dec 2026), its customer `customerIdOf(n)` with a made-up name.
 */
export function listedLead(n: number, overrides: Partial<LeadDetail> = {}): LeadDetail {
  const names = ["Jordan Sample", "Casey Placeholder", "Riley Example", "Morgan Test", "Avery Fictional", "Quinn Demo", "Taylor Mock", "Drew Sample", "Sam Placeholder", "Jamie Example", "Robin Test", "Alex Fictional"];
  return {
    id: `00000000-0000-4000-81ea-${n.toString(16).padStart(12, "0")}`,
    rooftopId: "00000000-0000-4000-8000-0000000000c1",
    customerId: customerIdOf(n),
    leadSourceId: "00000000-0000-4000-8000-00000000a501",
    type: "Sales",
    status: "New",
    receivedAt: new Date(Date.parse("2026-12-18T15:00:00Z") - n * 3_600_000).toISOString(),
    assignedUserId: fakeMe.userId,
    bdcUserId: null,
    firstResponseAt: null,
    duplicateOfLeadId: null,
    vehicleOfInterestId: null,
    desiredYear: null,
    desiredMake: null,
    desiredModel: null,
    tradeInDescription: null,
    rowVersion: leadVersion(6000 + n),
    releasedAt: null,
    customerDisplayName: names[(n - 1) % names.length] ?? "Jordan Sample",
    leadSourceName: "Example Cars Online",
    assignedUserDisplayName: fakeMe.displayName,
    ...overrides,
  };
}

const leadStatuses = ["New", "Working", "Converted", "Duplicate", "Bad", "Lost"];
const categories = ["Internet", "Phone", "WalkIn", "Referral", "Event", "Service", "Marketing"];
const leadTypes = ["Sales", "Service", "Parts", "Finance"];
const duplicateWindowMs = 72 * 3_600_000;

export function emptyLeads(): LeadsState {
  return { leads: [], opportunities: [], staleOn: [], refuse: {}, dropOn: [], nextVersion: 7000, sources: [], namesUnavailable: false, nextLead: 9100 };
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
    requests.push({ operation, method: request.method, path: url.pathname, body, ifMatch: request.headers.get("If-Match"), query: Object.fromEntries(url.searchParams) });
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
    http.get("/api/leads", async ({ request }) => {
      const early = await before("listLeads", request, undefined);
      if (early !== undefined) return early;
      if (!anywhere("lead.read")) return forbidden();
      const url = new URL(request.url);
      const q = (name: string) => url.searchParams.get(name);
      const page = Number(q("page") ?? "1");
      const size = Number(q("pageSize") ?? "25");
      const errors: Record<string, string> = {};
      if (!(page >= 1)) errors["page"] = "Must be 1 or more.";
      if (!(size >= 1 && size <= 100)) errors["pageSize"] = "Must be between 1 and 100.";
      const status = q("status");
      if (status !== null && !leadStatuses.includes(status)) errors["status"] = "Must be one of New, Working, Converted, Duplicate, Bad, Lost.";
      const assignedTo = q("assignedTo");
      if (assignedTo !== null && !["me", "unassigned"].includes(assignedTo.toLowerCase()) && !/^[0-9a-f-]{36}$/i.test(assignedTo)) {
        errors["assignedTo"] = "Must be me, unassigned or a user id.";
      }
      if (Object.keys(errors).length > 0) return invalid(errors);
      const store = q("rooftopId");
      if (store !== null && !holds("lead.read", store)) return notFound("The rooftop was not found.");
      const from = q("receivedFrom");
      const to = q("receivedTo");
      const rows = state.leads
        .filter((l) => holds("lead.read", l.rooftopId) && (store === null || same(l.rooftopId, store)))
        .filter((l) => status === null || l.status === status)
        .filter((l) =>
          assignedTo === null
            ? true
            : assignedTo.toLowerCase() === "me"
              ? same(l.assignedUserId, fakeMe.userId)
              : assignedTo.toLowerCase() === "unassigned"
                ? l.assignedUserId === null
                : same(l.assignedUserId, assignedTo),
        )
        .filter((l) => (from === null || Date.parse(l.receivedAt) >= Date.parse(from)) && (to === null || Date.parse(l.receivedAt) <= Date.parse(to)))
        .sort((a, b) => Date.parse(b.receivedAt) - Date.parse(a.receivedAt) || a.id.localeCompare(b.id));
      const items = rows.slice((page - 1) * size, page * size).map((l) => ({
        id: l.id,
        rooftopId: l.rooftopId,
        customerId: l.customerId,
        leadSourceId: l.leadSourceId,
        type: l.type,
        status: l.status,
        receivedAt: l.receivedAt,
        assignedUserId: l.assignedUserId,
        bdcUserId: l.bdcUserId,
        firstResponseAt: l.firstResponseAt,
        duplicateOfLeadId: l.duplicateOfLeadId,
        releasedAt: l.releasedAt,
        customerDisplayName: l.customerDisplayName,
        leadSourceName: l.leadSourceName,
        assignedUserDisplayName: l.assignedUserId === null ? null : state.namesUnavailable ? "Name unavailable" : l.assignedUserDisplayName,
      }));
      return HttpResponse.json({ items, page, pageSize: size, total: rows.length });
    }),

    http.get("/api/crm/lead-sources", async ({ request }) => {
      const early = await before("listLeadSources", request, undefined);
      if (early !== undefined) return early;
      if (!anywhere("lead.read")) return forbidden();
      return HttpResponse.json([...state.sources].sort((a, b) => a.name.localeCompare(b.name) || a.id.localeCompare(b.id)).slice(0, 500));
    }),

    http.post("/api/leads", async ({ request }) => {
      const body = (await request.json()) as Schemas["LeadManualLeadRequest"];
      const early = await before("createLead", request, body);
      if (early !== undefined) return early;
      if (!anywhere("lead.write")) return forbidden();
      const errors: Record<string, string> = {};
      const storeId = body.rooftopId ?? null;
      if (storeId === null) errors["rooftopId"] = "Required.";
      else if (!holds("lead.write", storeId)) return notFound("The rooftop was not found.");
      const source = body.sourceName?.trim() ?? "";
      if (source === "" || source.length > 100) errors["sourceName"] = "Required, at most 100 characters.";
      if (!categories.includes(body.category ?? "")) errors["category"] = `Must be one of ${categories.join(", ")}.`;
      if (!leadTypes.includes(body.type ?? "")) errors["type"] = `Must be one of ${leadTypes.join(", ")}.`;
      const person = body.person;
      let email: string | null = null;
      let phone: string | null = null;
      if (person === null) errors["person"] = "Required.";
      else {
        if ((person.email ?? "").trim() !== "" && (email = normalizeEmail(person.email ?? "")) === null) errors["person.email"] = "Not a valid email address.";
        if ((person.phone ?? "").trim() !== "" && (phone = normalizePhone(person.phone ?? "")) === null) errors["person.phone"] = "Not a valid phone number.";
        if (email === null && phone === null && errors["person.email"] === undefined && errors["person.phone"] === undefined) {
          errors["person"] = "An email address or a phone number is required.";
        }
        for (const field of ["firstName", "lastName", "postalCode"] as const) {
          if ((person[field] ?? "").length > 100) errors[`person.${field}`] = "At most 100 characters.";
        }
      }
      const consentGiven = body.consent;
      if (consentGiven !== null) {
        if (!["Call", "Sms", "Email"].includes(consentGiven.channel ?? "")) errors["consent.channel"] = "Must be Call, Sms or Email.";
        const point = consentGiven.channel === "Email" ? normalizeEmail(consentGiven.contactPoint ?? "") : normalizePhone(consentGiven.contactPoint ?? "");
        if (consentGiven.channel != null && point === null) errors["consent.contactPoint"] = "Not a valid contact point for the channel.";
        if ((consentGiven.textShown ?? "").trim() === "") errors["consent.textShown"] = "Required.";
        if (consentGiven.capturedAt == null) errors["consent.capturedAt"] = "Required.";
      }
      if ((body.comments ?? "").length > 4000) errors["comments"] = "At most 4000 characters.";
      if ((body.tradeIn ?? "").length > 500) errors["tradeIn"] = "At most 500 characters.";
      if (Object.keys(errors).length > 0 || storeId === null || person === null) return invalid(errors);

      // The customer: matched by email or phone, or made (as CustomerService.CreateFromMatchAsync does, without the ambiguous case).
      const n = (state.nextLead += 1);
      let customer = customers.customers.find(
        (c) => (email !== null && c.emails.some((e) => e.address.toLowerCase() === email)) || (phone !== null && c.phones.some((p) => normalizePhone(p.number) === phone)),
      );
      if (customer === undefined) {
        customer = customer360(n, {
          firstName: person.firstName?.trim() || null,
          lastName: person.lastName?.trim() || null,
          primaryRooftopId: storeId,
          emails: email === null ? [] : [{ id: `00000000-0000-4000-8e3a-${n.toString(16).padStart(12, "0")}`, address: email, label: "Other", isPrimary: true, consents: [], undeliverableAt: null, undeliverableReason: null }],
          phones: phone === null ? [] : [{ id: `00000000-0000-4000-8e3b-${n.toString(16).padStart(12, "0")}`, number: phone, label: "Mobile", isPrimary: true, consents: [] }],
        });
        customers.customers.push(customer);
      }
      const display = [customer.firstName, customer.lastName].filter((part) => part !== null && part !== "").join(" ") || null;
      const at = now();
      const type = body.type as LeadDetail["type"];
      const original = state.leads.find(
        (l) =>
          same(l.customerId, customer.id) &&
          same(l.rooftopId, storeId) &&
          l.type === type &&
          (l.status === "New" || l.status === "Working") &&
          Math.abs(Date.parse(l.receivedAt) - Date.parse(at)) <= duplicateWindowMs,
      );
      const known = state.sources.find((s) => s.name.toLowerCase() === source.toLowerCase());
      const sourceRow = known ?? { id: `00000000-0000-4000-8a50-${n.toString(16).padStart(12, "0")}`, name: source, category: body.category as LeadSourceOption["category"] };
      if (known === undefined) state.sources.push(sourceRow);
      // Task 6A: a hand-entered lead routing gives nobody goes to the person who entered it, when they may hold leads at the store.
      const assignee = original === undefined && eligible(fakeMe.userId, storeId) && holds("lead.write", storeId) ? fakeMe.userId : null;
      const created = listedLead(n, {
        id: `00000000-0000-4000-81ea-${n.toString(16).padStart(12, "0")}`,
        rooftopId: storeId,
        customerId: customer.id,
        leadSourceId: sourceRow.id,
        type,
        status: original === undefined ? "New" : "Duplicate",
        duplicateOfLeadId: original?.id ?? null,
        receivedAt: at,
        assignedUserId: assignee,
        assignedUserDisplayName: assignee === null ? null : (nameOf(assignee, storeId) ?? fakeMe.displayName),
        desiredYear: body.vehicle?.year ?? null,
        desiredMake: body.vehicle?.make ?? null,
        desiredModel: body.vehicle?.model ?? null,
        tradeInDescription: body.tradeIn ?? null,
        customerDisplayName: display,
        leadSourceName: sourceRow.name,
        rowVersion: newVersion(),
      });
      state.leads.unshift(created);
      customer.leads.unshift({
        id: created.id,
        rooftopId: storeId,
        type,
        status: created.status,
        receivedAt: at,
        assignedUserId: assignee,
        duplicateOfLeadId: created.duplicateOfLeadId,
        assignedUserDisplayName: created.assignedUserDisplayName,
      });
      if (original === undefined && type === "Sales") {
        const opportunity: OpportunityDetail = {
          id: `00000000-0000-4000-80f0-${n.toString(16).padStart(12, "0")}`,
          rooftopId: storeId,
          customerId: customer.id,
          leadId: created.id,
          stage: "New",
          salespersonId: assignee,
          managerId: null,
          expectedCloseDate: null,
          lostReason: null,
          dealId: null,
          closedAt: null,
          rowVersion: newVersion(),
        };
        state.opportunities.push(opportunity);
        customer.opportunities.unshift({
          id: opportunity.id,
          rooftopId: storeId,
          leadId: created.id,
          stage: "New",
          salespersonId: assignee,
          expectedCloseDate: null,
          dealId: null,
          salespersonDisplayName: created.assignedUserDisplayName,
        });
      }
      if ((body.comments ?? "").trim() !== "") {
        (messages.timeline[customer.id.toLowerCase()] ??= []).unshift(
          timelineItem({ type: "Activity", id: `00000000-0000-4000-8e7b-${n.toString(16).padStart(12, "0")}`, at, kind: "Note", direction: "Inbound", body: body.comments ?? null, leadId: created.id }),
        );
      }
      const lost = state.failAfterCreate;
      if (lost !== undefined) {
        state.failAfterCreate = undefined;
        if (lost.network === true) return HttpResponse.error();
        return problemResponse(lost.status, lost.slug, lost.title ?? "Refused.");
      }
      return HttpResponse.json({ leadId: created.id, outcome: original === undefined ? "Created" : "Duplicate" }, { status: 201, headers: { Location: `/api/leads/${created.id}` } });
    }),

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
