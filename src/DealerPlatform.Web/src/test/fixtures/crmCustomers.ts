import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { problemResponse } from "../handlers";

/**
 * Customers for the CRM fake (Task 10), typed from the generated schema, answering as `CustomerEndpoints` does: search by an exact email,
 * an exact phone number or the first letters (2 or more) of a last name or company name, everyone when the search is empty; create with
 * the server's field errors; the customer page with its ETag; the profile's merge patch with If-Match (428 without, 412 stale, 404 for a
 * primary store outside the caller's `customer.write` stores, 400 for an unknown key); contact points (409 for one the customer has);
 * consent (409 `opted-out` for an agreement over an opt-out). Every value is made up: example.com addresses, 555 numbers.
 */
type Schemas = components["schemas"];
type MeRooftop = Schemas["MeRooftop"];
export type Customer360 = Schemas["Customer360"];
export type CustomerListItem = Schemas["CustomerListItem"];
export type CustomerEmailView = Schemas["CustomerEmailView"];
export type CustomerPhoneView = Schemas["CustomerPhoneView"];
export type CustomerConsentView = Schemas["CustomerConsentView"];

/** The last four of an SSN and the sensitive record's version the server sends today: values used nowhere else in the fixtures. */
export const sensitiveFixture = { ssnLast4: "7319", sensitiveRowVersion: "U0VOU0lUSVZFUlY=" } as const;

const customerId = (n: number) => `00000000-0000-4000-80c5-${n.toString(16).padStart(12, "0")}`;
const pointId = (n: number) => `00000000-0000-4000-80c6-${n.toString(16).padStart(12, "0")}`;

/** Made-up people, by number: first and last names. */
const people: readonly (readonly [string, string])[] = [
  ["Jordan", "Sample"],
  ["Casey", "Placeholder"],
  ["Riley", "Example"],
  ["Morgan", "Test"],
  ["Avery", "Fictional"],
  ["Quinn", "Demo"],
  ["Taylor", "Mock"],
  ["Drew", "Sample"],
];

/** A consent row as the server shows it (the latest per channel and point). */
export function consent(channel: CustomerConsentView["channel"], status: CustomerConsentView["status"], capturedAt = "2026-12-12T15:00:00Z"): CustomerConsentView {
  return { channel, status, capturedAt, source: "staff:00000000-0000-4000-80b0-000000000001", basis: "Verbal" };
}

export function emailPoint(n: number, overrides: Partial<CustomerEmailView> = {}): CustomerEmailView {
  return { id: pointId(n), address: `customer${String(n)}@example.com`, label: "Home", isPrimary: true, consents: [], undeliverableAt: null, undeliverableReason: null, ...overrides };
}

export function phonePoint(n: number, overrides: Partial<CustomerPhoneView> = {}): CustomerPhoneView {
  return { id: pointId(500 + n), number: `+155501000${String(n % 100).padStart(2, "0")}`, label: "Mobile", isPrimary: true, consents: [], ...overrides };
}

/** Customer `n`: an Individual with one email and one phone, no consent recorded, the two sensitive values the server sends. */
export function customer360(n: number, overrides: Partial<Customer360> = {}): Customer360 {
  const [firstName, lastName] = people[(n - 1) % people.length] ?? ["Jordan", "Sample"];
  return {
    id: customerId(n),
    type: "Individual",
    firstName,
    lastName,
    companyName: null,
    preferredContactMethod: null,
    preferredLanguage: null,
    primaryRooftopId: null,
    ownerUserId: null,
    lifecycleStage: "Prospect",
    source: null,
    possibleDuplicate: false,
    createdAt: "2026-12-01T15:00:00Z",
    rowVersion: "AAAAAAAAB9E=",
    ...sensitiveFixture,
    emails: [emailPoint(n)],
    phones: [phonePoint(n)],
    vehicles: [],
    leads: [],
    opportunities: [],
    deals: [],
    repairOrders: [],
    activities: [],
    ...overrides,
  };
}

export const customerIdOf = customerId;

/** The list row the server builds from a customer: the primary email and phone. */
export function listRowOf(c: Customer360): CustomerListItem {
  return {
    id: c.id,
    type: c.type,
    firstName: c.firstName,
    lastName: c.lastName,
    companyName: c.companyName,
    primaryEmail: c.emails.find((e) => e.isPrimary)?.address ?? null,
    primaryPhone: c.phones.find((p) => p.isPrimary)?.number ?? null,
    primaryRooftopId: c.primaryRooftopId,
    possibleDuplicate: c.possibleDuplicate,
  };
}

/** One request the customers fake answered: the query string, the body and the If-Match header, for the tests' checks. */
export interface CustomerRequest {
  method: string;
  path: string;
  query: Record<string, string>;
  body: unknown;
  ifMatch: string | null;
}

export interface CustomerFailure {
  status: number;
  slug: string;
  title: string;
  times: number;
  /** Extra problem members (field errors). */
  extra?: Record<string, unknown> | undefined;
  /** No answer at all (the connection dropped): `status` and the rest are ignored. */
  network?: boolean | undefined;
}

export interface CustomersState {
  customers: Customer360[];
  /** The next `times` answers to "METHOD /path" (the path as sent; `/api/customers/{id}` with the id) are this problem. */
  failing: Record<string, CustomerFailure>;
  /** The id the next created customer gets. */
  nextId: number;
  /**
   * The dealership's consent, as the server keeps it: by channel and normalised number or address, for every customer (a removed and
   * re-added point, or another customer given the same point, shows the same consent). Seeded from the customers' points when the
   * handlers are made; a point's own `consents` are used only where this holds nothing for it.
   */
  consents?: Record<string, CustomerConsentView>;
  /** The customer page answers without its ETag header (a proxy dropped it). */
  noEtag?: boolean;
}

const consentKey = (channel: string, point: string) => `${channel}:${point}`;

/** The latest consent of a point for the whole dealership (the fake's store, else the point's own row on `customer`). */
export function pointConsent(state: CustomersState, channel: "Sms" | "Email", point: string, customer: Customer360): "OptIn" | "OptOut" | undefined {
  const stored = state.consents?.[consentKey(channel, point)];
  if (stored !== undefined) return stored.status;
  const own = channel === "Email" ? customer.emails.find((e) => e.address === point)?.consents : customer.phones.find((p) => p.number === point)?.consents;
  return own?.find((c) => c.channel === channel)?.status;
}

/** "+15550100001" for "(555) 010-0001", "555-010-0001", "15550100001"; null when it is not 10 digits (11 starting with 1). */
export function normalizePhone(raw: string): string | null {
  const digits = raw.replace(/\D/g, "");
  if (digits.length === 10) return `+1${digits}`;
  if (digits.length === 11 && digits.startsWith("1")) return `+${digits}`;
  return null;
}

export const normalizeEmail = (raw: string) => {
  const email = raw.trim().toLowerCase();
  return email.includes("@") && email.length <= 254 ? email : null;
};

const sortName = (c: Customer360) => (c.lastName ?? c.companyName ?? "").toLowerCase();
const labels = ["Home", "Work", "Mobile", "Other"];
const invalid = (errors: Record<string, string>) => problemResponse(400, "validation-failed", "The request is not valid.", { errors });
const conflict = (title: string) => problemResponse(409, "conflict", title);

export interface CustomerHandlerOptions {
  /** The stores `/api/me` lists now, for the primary store rule. */
  stores: () => MeRooftop[];
  /** Stamps new consent. */
  now: () => string;
  /** Waits while a test holds the request (a loading state). */
  hold: (request: Request) => Promise<void>;
}

export function customerHandlers(state: CustomersState, requests: CustomerRequest[], { stores, now, hold }: CustomerHandlerOptions): HttpHandler[] {
  const find = (id: string | readonly string[] | undefined) => state.customers.find((c) => typeof id === "string" && c.id.toLowerCase() === id.toLowerCase());
  const writeStores = () => stores().filter((s) => s.permissions.includes("customer.write")).map((s) => s.rooftopId.toLowerCase());

  async function record(request: Request): Promise<Response | undefined> {
    await hold(request);
    const url = new URL(request.url);
    let body: unknown = undefined;
    if (request.method !== "GET" && request.method !== "DELETE") {
      try {
        body = await request.clone().json();
      } catch {
        body = undefined;
      }
    }
    requests.push({ method: request.method, path: url.pathname, query: Object.fromEntries(url.searchParams), body, ifMatch: request.headers.get("If-Match") });
    const failure = state.failing[`${request.method} ${url.pathname}`];
    if (failure !== undefined && failure.times > 0) {
      failure.times -= 1;
      if (failure.network === true) return HttpResponse.error();
      return problemResponse(failure.status, failure.slug, failure.title, failure.extra);
    }
    return undefined;
  }

  const bump = (c: Customer360) => {
    const n = Number.parseInt(atob(c.rowVersion).split("").map((ch) => ch.charCodeAt(0).toString(16).padStart(2, "0")).join(""), 16) + 1;
    const hex = n.toString(16).padStart(16, "0");
    c.rowVersion = btoa(hex.match(/../g)?.map((h) => String.fromCharCode(Number.parseInt(h, 16))).join("") ?? "");
  };
  const etag = (c: Customer360) => `"${c.rowVersion}"`;

  // Consent belongs to the point for the whole dealership (`ContactConsent` keyed by channel and point), seeded from the fixtures.
  const consents = (state.consents ??= {});
  for (const c of state.customers) {
    for (const p of c.phones) for (const row of p.consents) consents[consentKey(row.channel, p.number)] ??= row;
    for (const e of c.emails) for (const row of e.consents) consents[consentKey(row.channel, e.address)] ??= row;
  }
  /** The customer as the server answers it: each point's latest consent per channel from the dealership's consent. */
  const withConsent = (c: Customer360): Customer360 => {
    const copy = structuredClone(c);
    const merged = (own: CustomerConsentView[], point: string, channels: readonly CustomerConsentView["channel"][]) =>
      channels.flatMap((channel) => {
        const row = consents[consentKey(channel, point)] ?? own.find((x) => x.channel === channel);
        return row === undefined ? [] : [row];
      });
    for (const p of copy.phones) p.consents = merged(p.consents, p.number, ["Sms", "Call"]);
    for (const e of copy.emails) e.consents = merged(e.consents, e.address, ["Email"]);
    return copy;
  };

  return [
    http.get("/api/customers", async ({ request }) => {
      const refused = await record(request);
      if (refused !== undefined) return refused;
      const url = new URL(request.url);
      const page = Number(url.searchParams.get("page") ?? "1");
      const pageSize = Number(url.searchParams.get("pageSize") ?? "25");
      if (!(page >= 1)) return invalid({ page: "Must be 1 or more." });
      if (!(pageSize >= 1 && pageSize <= 100)) return invalid({ pageSize: "Must be between 1 and 100." });
      const q = url.searchParams.get("q") ?? "";
      let found = state.customers;
      if (q.trim() !== "") {
        const email = q.includes("@") ? normalizeEmail(q) : null;
        const phone = normalizePhone(q);
        const prefix = q.trim().length >= 2 ? q.trim().toLowerCase() : null;
        if (email === null && phone === null && prefix === null) {
          return invalid({ q: "Search for an email, a phone number, or at least 2 characters of a last or company name." });
        }
        found = found.filter(
          (c) =>
            (email !== null && c.emails.some((e) => e.address === email)) ||
            (phone !== null && c.phones.some((p) => p.number === phone)) ||
            (prefix !== null && ((c.lastName?.toLowerCase().startsWith(prefix) ?? false) || (c.companyName?.toLowerCase().startsWith(prefix) ?? false))),
        );
      }
      const sorted = [...found].sort((a, b) => sortName(a).localeCompare(sortName(b)) || (a.firstName ?? "").localeCompare(b.firstName ?? "") || a.id.localeCompare(b.id));
      const items = sorted.slice((page - 1) * pageSize, page * pageSize).map(listRowOf);
      return HttpResponse.json({ items, page, pageSize, total: sorted.length });
    }),

    http.post("/api/customers", async ({ request }) => {
      const refused = await record(request);
      if (refused !== undefined) return refused;
      const body = (requests.at(-1)?.body ?? {}) as Schemas["CustomerCreateCustomerRequest"];
      const errors: Record<string, string> = {};
      const clean = (v: string | null | undefined) => (v === null || v === undefined || v.trim() === "" ? null : v.trim());
      if (body.type !== "Individual" && body.type !== "Business") errors["type"] = "Must be Individual or Business.";
      else if (body.type === "Business" && clean(body.companyName) === null) errors["companyName"] = "A business customer needs a company name.";
      else if (body.type === "Individual" && clean(body.firstName) === null && clean(body.lastName) === null) errors["lastName"] = "An individual customer needs a first or last name.";
      (body.emails ?? []).forEach((e, i) => {
        if (normalizeEmail(e.address ?? "") === null) errors[`emails[${String(i)}].address`] = "Not a valid email address.";
      });
      (body.phones ?? []).forEach((p, i) => {
        // The real server also refuses numbers no one has (one repeated digit): the fake does the same so a test can see the server's word.
        const number = normalizePhone(p.number ?? "");
        if (number === null || /^\+1(\d)\1{9}$/.test(number)) errors[`phones[${String(i)}].number`] = "Not a valid phone number.";
      });
      if (Object.keys(errors).length > 0) return invalid(errors);
      if (body.primaryRooftopId != null && !writeStores().includes(body.primaryRooftopId.toLowerCase())) {
        return problemResponse(404, "not-found", "The rooftop was not found.");
      }
      const id = customerId(state.nextId);
      state.nextId += 1;
      const emails = (body.emails ?? []).map((e, i) => emailPoint(900 + i, { address: normalizeEmail(e.address ?? "") ?? "", label: e.label ?? "Other", isPrimary: false }));
      const phones = (body.phones ?? []).map((p, i) => phonePoint(900 + i, { number: normalizePhone(p.number ?? "") ?? "", label: p.label ?? "Mobile", isPrimary: false }));
      const primaryEmail = Math.max(0, (body.emails ?? []).findIndex((e) => e.isPrimary));
      const primaryPhone = Math.max(0, (body.phones ?? []).findIndex((p) => p.isPrimary));
      if (emails[primaryEmail] !== undefined) emails[primaryEmail].isPrimary = true;
      if (phones[primaryPhone] !== undefined) phones[primaryPhone].isPrimary = true;
      state.customers.push(
        customer360(1, {
          id,
          type: body.type ?? "Individual",
          firstName: clean(body.firstName),
          lastName: clean(body.lastName),
          companyName: clean(body.companyName),
          primaryRooftopId: body.primaryRooftopId ?? null,
          ssnLast4: null,
          sensitiveRowVersion: null,
          emails,
          phones,
        }),
      );
      return HttpResponse.json({ id }, { status: 201 });
    }),

    http.get("/api/customers/:id", async ({ request, params }) => {
      const refused = await record(request);
      if (refused !== undefined) return refused;
      const c = find(params["id"]);
      if (c === undefined) return problemResponse(404, "not-found", "The customer was not found.");
      return HttpResponse.json(withConsent(c), { headers: state.noEtag === true ? {} : { ETag: etag(c) } });
    }),

    http.patch("/api/customers/:id", async ({ request, params }) => {
      const refused = await record(request);
      if (refused !== undefined) return refused;
      const ifMatch = request.headers.get("If-Match");
      if (ifMatch === null) return problemResponse(428, "precondition-required", "This update needs an If-Match header.");
      const c = find(params["id"]);
      if (c === undefined) return problemResponse(404, "not-found", "The customer was not found.");
      if (ifMatch !== etag(c)) return problemResponse(412, "precondition-failed", "The resource was changed by someone else.");
      const body = requests.at(-1)?.body as Record<string, unknown>;
      const errors: Record<string, string> = {};
      const next = { ...c };
      for (const [key, value] of Object.entries(body)) {
        switch (key) {
          case "type":
            if (value === "Individual" || value === "Business") next.type = value;
            else errors[key] = "Must be Individual or Business.";
            break;
          case "firstName":
          case "lastName":
          case "companyName":
            if (value !== null && typeof value !== "string") errors[key] = "Must be a string or null.";
            else next[key] = typeof value === "string" && value.trim() !== "" ? value.trim() : null;
            break;
          case "preferredContactMethod":
            if (value === null || value === "Call" || value === "Sms" || value === "Email") next.preferredContactMethod = value;
            else errors[key] = "Must be Call, Sms, Email or null.";
            break;
          case "lifecycleStage":
            if (value === "Prospect" || value === "Customer" || value === "Lost") next.lifecycleStage = value;
            else errors[key] = "Must be Prospect, Customer or Lost.";
            break;
          case "possibleDuplicate":
            if (typeof value === "boolean") next.possibleDuplicate = value;
            else errors[key] = "Must be true or false.";
            break;
          case "primaryRooftopId":
            if (value === null) next.primaryRooftopId = null;
            else if (typeof value === "string") next.primaryRooftopId = value;
            else errors[key] = "Must be a rooftop id or null.";
            break;
          default:
            errors[key] = "Unknown or read-only property.";
        }
      }
      if (next.type === "Business" && next.companyName === null) errors["companyName"] ??= "A business customer needs a company name.";
      if (next.type === "Individual" && next.firstName === null && next.lastName === null) errors["lastName"] ??= "An individual customer needs a first or last name.";
      if (Object.keys(errors).length > 0) return invalid(errors);
      if ("primaryRooftopId" in body && typeof body["primaryRooftopId"] === "string" && !writeStores().includes(body["primaryRooftopId"].toLowerCase())) {
        return problemResponse(404, "not-found", "The rooftop was not found.");
      }
      Object.assign(c, next);
      bump(c);
      return new HttpResponse(null, { status: 204, headers: { ETag: etag(c) } });
    }),

    http.post("/api/customers/:id/emails", async ({ request, params }) => {
      const refused = await record(request);
      if (refused !== undefined) return refused;
      const c = find(params["id"]);
      if (c === undefined) return problemResponse(404, "not-found", "The customer was not found.");
      const body = requests.at(-1)?.body as Schemas["CustomerEmailRequest"];
      const address = normalizeEmail(body.address ?? "");
      if (address === null) return invalid({ address: "Not a valid email address." });
      if (body.label != null && !labels.includes(body.label)) return invalid({ label: "Must be Home, Work, Mobile or Other." });
      if (c.emails.some((e) => e.address === address)) return conflict("The customer already has this email address, or it was changed at the same time.");
      const primary = body.isPrimary || c.emails.every((e) => !e.isPrimary);
      if (primary) for (const e of c.emails) e.isPrimary = false;
      const added = emailPoint(700 + c.emails.length + c.phones.length, { address, label: body.label ?? "Other", isPrimary: primary });
      c.emails.push(added);
      return HttpResponse.json({ id: added.id }, { status: 201 });
    }),

    http.post("/api/customers/:id/phones", async ({ request, params }) => {
      const refused = await record(request);
      if (refused !== undefined) return refused;
      const c = find(params["id"]);
      if (c === undefined) return problemResponse(404, "not-found", "The customer was not found.");
      const body = requests.at(-1)?.body as Schemas["CustomerPhoneRequest"];
      const number = normalizePhone(body.number ?? "");
      if (number === null) return invalid({ number: "Not a valid phone number." });
      if (body.label != null && !labels.includes(body.label)) return invalid({ label: "Must be Home, Work, Mobile or Other." });
      if (c.phones.some((p) => p.number === number)) return conflict("The customer already has this phone number, or it was changed at the same time.");
      const primary = body.isPrimary || c.phones.every((p) => !p.isPrimary);
      if (primary) for (const p of c.phones) p.isPrimary = false;
      const added = phonePoint(700 + c.emails.length + c.phones.length, { number, label: body.label ?? "Mobile", isPrimary: primary });
      c.phones.push(added);
      return HttpResponse.json({ id: added.id }, { status: 201 });
    }),

    http.delete("/api/customers/:id/emails/:pointId/undeliverable", async ({ request, params }) => {
      const refused = await record(request);
      if (refused !== undefined) return refused;
      const c = find(params["id"]);
      const email = c?.emails.find((e) => e.id === params["pointId"]);
      if (c === undefined || email === undefined) return problemResponse(404, "not-found", "The email address was not found.");
      for (const other of state.customers) {
        for (const e of other.emails) {
          if (e.address === email.address) {
            e.undeliverableAt = null;
            e.undeliverableReason = null;
          }
        }
      }
      return new HttpResponse(null, { status: 204 });
    }),

    http.delete("/api/customers/:id/:kind/:pointId", async ({ request, params }) => {
      const refused = await record(request);
      if (refused !== undefined) return refused;
      const c = find(params["id"]);
      const kind = params["kind"];
      if (c === undefined || (kind !== "emails" && kind !== "phones")) return problemResponse(404, "not-found", "Not found.");
      const list: { id: string; isPrimary: boolean }[] = kind === "emails" ? c.emails : c.phones;
      const point = list.find((p) => p.id === params["pointId"]);
      if (point === undefined) return problemResponse(404, "not-found", kind === "emails" ? "The email address was not found." : "The phone number was not found.");
      const rest = list.filter((p) => p.id !== point.id);
      if (point.isPrimary && rest[0] !== undefined) rest[0].isPrimary = true;
      if (kind === "emails") c.emails = c.emails.filter((p) => p.id !== point.id);
      else c.phones = c.phones.filter((p) => p.id !== point.id);
      return new HttpResponse(null, { status: 204 });
    }),

    http.post("/api/customers/:id/consents", async ({ request, params }) => {
      const refused = await record(request);
      if (refused !== undefined) return refused;
      const c = find(params["id"]);
      if (c === undefined) return problemResponse(404, "not-found", "The customer was not found.");
      const body = requests.at(-1)?.body as Schemas["CustomerConsentRequest"];
      const channel = body.channel;
      const status = body.status;
      if ((channel !== "Sms" && channel !== "Email" && channel !== "Call") || (status !== "OptIn" && status !== "OptOut")) {
        return invalid({ channel: "Must be Call, Sms or Email." });
      }
      const wanted = channel === "Email" ? normalizeEmail(body.contactPoint ?? "") : normalizePhone(body.contactPoint ?? "");
      const owned = channel === "Email" ? c.emails.some((e) => e.address === wanted) : c.phones.some((p) => p.number === wanted);
      if (wanted === null || !owned) {
        return invalid({ contactPoint: channel === "Email" ? "Must be one of the customer's email addresses." : "Must be one of the customer's phone numbers." });
      }
      const key = consentKey(channel, wanted);
      const ownRow = (channel === "Email" ? c.emails.find((e) => e.address === wanted)?.consents : c.phones.find((p) => p.number === wanted)?.consents)?.find(
        (x) => x.channel === channel,
      );
      const latest = consents[key] ?? ownRow;
      if (status === "OptIn" && latest?.status === "OptOut") {
        return problemResponse(409, "opted-out", "The contact point is opted out.");
      }
      consents[key] = consent(channel, status, now());
      return HttpResponse.json({ id: pointId(990) }, { status: 201 });
    }),
  ];
}
