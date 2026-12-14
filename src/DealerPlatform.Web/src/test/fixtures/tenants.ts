import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { emailProblem, nameProblem, serverTrim } from "../../features/admin/people/personRules";
import { problemResponse } from "../handlers";

export type TenantSummary = components["schemas"]["OpsTenantSummary"];
export type ChannelSummary = components["schemas"]["OpsChannelSummary"];

/**
 * Made-up dealer list data for tests. Every name is invented, and every id is a zero-pattern UUID
 * (`00000000-0000-4000-8000-0000000NNNNN`), so nothing here can be a real dealership.
 */

/** The fixed fake tenant id number `n` (1 and up). */
export function fakeTenantId(n: number): string {
  return `00000000-0000-4000-8000-${n.toString(16).padStart(12, "0")}`;
}

/** A channel summary: `live` of `rooftops` live, managed unless `dealerOwned`. */
export function channel(liveRooftops: number, rooftops: number, dealerOwned = false): ChannelSummary {
  return { rooftops, liveRooftops, dealerOwned };
}

/**
 * One row as `GET /ops/tenants` returns it. Defaults: Active, two stores, texting live at one, email not started, created
 * 9 Dec 2026 at noon UTC (noon, so the local date is the same in every time zone from UTC-11 to UTC+11).
 */
export function tenantSummary(overrides: Partial<TenantSummary> & { name: string }): TenantSummary {
  return {
    id: fakeTenantId(1),
    status: "Active",
    trialEndsAt: null,
    createdAt: "2026-12-09T12:00:00Z",
    rooftopCount: 2,
    sms: channel(1, 2),
    email: channel(0, 2),
    summaryAvailable: true,
    ...overrides,
  };
}

/** A row whose figures could not be read: the server sends nulls and `summaryAvailable: false`. */
export function tenantWithoutSummary(overrides: Partial<TenantSummary> & { name: string }): TenantSummary {
  return tenantSummary({ rooftopCount: null, sms: null, email: null, summaryAvailable: false, ...overrides });
}

/** `count` active dealers named "Example Motors 001", "Example Motors 002", ... with ids from `firstId` up. */
export function manyTenants(count: number, firstId = 1000): TenantSummary[] {
  return Array.from({ length: count }, (_, i) =>
    tenantSummary({ id: fakeTenantId(firstId + i), name: `Example Motors ${String(i + 1).padStart(3, "0")}` }),
  );
}

export interface FakeTenantListOptions {
  /** Milliseconds to wait before answering (to see loading states). Default 0. */
  delay?: number;
}

export interface FakeTenantList {
  handler: ReturnType<typeof http.get>;
  /** The query string of every request answered, in order. */
  requests: URLSearchParams[];
  /** Replace the dealers the fake knows (for example to make results shrink). */
  setItems: (items: TenantSummary[]) => void;
}

const statuses = ["Trial", "Active", "Suspended", "Closed"] as const;
const maxSearchLength = 100;

/**
 * A fake of `GET /ops/tenants` with the server's rules (OpsTenantListEndpoints.ListAsync): `search` trimmed, at most 100 characters
 * (else 400), matched anywhere in the name ignoring case; `status` one of Trial, Active, Suspended or Closed ignoring case (else 400);
 * Closed rows only with `includeClosed=true` or `status=Closed`; ordered by name, then id; `take` clamped to 1..100 (default 50),
 * `skip` at least 0; a page past the end is empty but still carries the total.
 */
export function fakeTenantList(initial: TenantSummary[], { delay = 0 }: FakeTenantListOptions = {}): FakeTenantList {
  let items = initial;
  const requests: URLSearchParams[] = [];
  const handler = http.get("/ops/tenants", async ({ request }) => {
    const query = new URL(request.url).searchParams;
    requests.push(query);
    if (delay > 0) {
      await new Promise((resolve) => setTimeout(resolve, delay));
    }
    const rawSearch = query.get("search")?.trim() ?? "";
    if (rawSearch.length > maxSearchLength) {
      return problemResponse(400, "validation-failed", "The request is not valid.", { errors: { search: "At most 100 characters." } });
    }
    const rawStatus = query.get("status")?.trim() ?? "";
    const status = rawStatus === "" ? undefined : statuses.find((s) => s.toLowerCase() === rawStatus.toLowerCase());
    if (rawStatus !== "" && status === undefined) {
      return problemResponse(400, "validation-failed", "The request is not valid.", {
        errors: { status: "Must be Trial, Active, Suspended or Closed." },
      });
    }
    const includeClosed = query.get("includeClosed") === "true" || status === "Closed";
    const take = Math.min(Math.max(Number(query.get("take") ?? 50) || 50, 1), 100);
    const skip = Math.max(Number(query.get("skip") ?? 0) || 0, 0);
    const filtered = items
      .filter((t) => rawSearch === "" || t.name.toLowerCase().includes(rawSearch.toLowerCase()))
      .filter((t) => status === undefined || t.status === status)
      .filter((t) => includeClosed || t.status !== "Closed")
      .sort((a, b) => a.name.localeCompare(b.name, "en") || a.id.localeCompare(b.id));
    return HttpResponse.json({ total: filtered.length, items: filtered.slice(skip, skip + take) });
  });
  return {
    handler,
    requests,
    setItems: (next) => {
      items = next;
    },
  };
}

export type TenantDetail = components["schemas"]["OpsTenantDetail"];
export type RooftopView = components["schemas"]["OpsRooftopView"];
export type StatusRequest = components["schemas"]["OpsStatusRequest"];

/** The fixed fake rooftop (store) id number `n` (1 and up). */
export function fakeRooftopId(n: number): string {
  return `00000000-0000-4000-9000-${n.toString(16).padStart(12, "0")}`;
}

/**
 * One dealer as `GET /ops/tenants/{tenantId}` returns it: the list row's fields (same defaults as `tenantSummary`) plus its stores,
 * by default two invented ones in Eastern time, and its administrators still to accept an invitation (none by default).
 */
export function tenantDetail(overrides: Partial<TenantDetail> & { name: string }): TenantDetail {
  const { rooftops, pendingAdministrators, ...rest } = overrides;
  return {
    ...tenantSummary(rest),
    rooftops: rooftops ?? [
      { id: fakeRooftopId(1), name: "Example North Store", timeZone: "Eastern Standard Time" },
      { id: fakeRooftopId(2), name: "Example South Store", timeZone: "Eastern Standard Time" },
    ],
    pendingAdministrators: pendingAdministrators ?? [],
  };
}

/** The server's clock in `fakeDealer` unless a test gives its own: 10 Dec 2026, 3 pm UTC (10 am in New York, the tests' zone). */
export const fakeServerNow = new Date("2026-12-10T15:00:00Z");

export type OpsTenantPerson = components["schemas"]["OpsTenantPerson"];

/**
 * A person of the dealer as the fake keeps them: what `listTenantPeople` returns plus the address, which the fake keeps for the
 * "address in use" rule and never returns. Addresses are example.com ones.
 */
export interface OpsPersonFixture extends OpsTenantPerson {
  email: string;
}

/** A made-up person of a dealer: Active, joined, not an administrator, with an example.com address from the name. */
export function opsPerson(overrides: Partial<OpsPersonFixture> & { userId: string; displayName: string }): OpsPersonFixture {
  return {
    state: "Active",
    isAdministrator: false,
    joined: true,
    email: `${overrides.displayName.toLowerCase().replace(/[^a-z0-9]+/g, ".")}@example.com`,
    ...overrides,
  };
}

/** One staff people write the fake received: its operation, the person (none for an invitation) and its body. */
export interface OpsPeopleCall {
  operation: "make" | "invite" | "reset" | "resend";
  userId: string | undefined;
  body: Record<string, unknown> | undefined;
}

export interface FakeDealerOptions {
  /** The server's clock, for the "trial end must be in the future" rule. Default `fakeServerNow`. */
  now?: () => Date;
  /** Milliseconds to wait before answering a status change. Default 0. */
  statusDelay?: number;
  /**
   * The dealer's people (`listTenantPeople`). Default: one Invited administrator per `pendingAdministrators` entry of the dealer, as
   * the server derives that list.
   */
  people?: OpsPersonFixture[];
}

export interface FakeDealer {
  handlers: HttpHandler[];
  /** How many times `GET /ops/tenants/{tenantId}` was answered for this dealer. */
  detailRequests: () => number;
  /** Every body `POST /ops/tenants/{tenantId}/status` was sent, in order. */
  statusBodies: StatusRequest[];
  /** The dealer as the server holds it now. */
  current: () => TenantDetail;
  /** Change the dealer behind the page's back (for example someone else closes it). */
  setTenant: (next: TenantDetail) => void;
  /** Answer the next status changes with this instead of the server's rules (until set back to undefined). */
  answerStatusWith: (respond: (() => Response) | undefined) => void;
  /** The dealer's people as the server holds them now (addresses included: the fake's own record). */
  people: () => OpsPersonFixture[];
  /** Replace the dealer's people, as if someone changed them meanwhile (an invitation accepted, a person deactivated). */
  setPeople: (next: OpsPersonFixture[]) => void;
  /** How many times `GET .../people` was answered for this dealer. */
  peopleRequests: () => number;
  /** Every staff people write received (make, invite, reset, resend), in order, answered or refused. */
  peopleCalls: OpsPeopleCall[];
  /**
   * Answer the people writes with this instead of the server's rules (until set back to undefined). `operation` says which write it
   * is; return undefined to let the fake's rules answer it.
   */
  answerPeopleWith: (respond: ((operation: OpsPeopleCall["operation"]) => Response | undefined | Promise<Response | undefined>) | undefined) => void;
  /** The next make-administrator or reset notice email fails (the change stands: `noticeSent: false`). */
  failNextNotice: () => void;
  /** The next invitation email fails (the invitation stands: `invitationSent: false`; a resend answers 502 `invite-email-failed`). */
  failNextInvitation: () => void;
  /** The dealership has no administrator role (make and invite answer 409 `conflict`). */
  setNoAdministratorRole: (none: boolean) => void;
  /** Count `n` two-factor resets toward the hourly limit (as if the dealer's own administrators had made them). */
  spendResets: (n: number) => void;
}

/** The server's two-factor reset limit per dealership per hour (dealer and staff together), and the fake's Retry-After. */
export const opsResetLimit = 10;
export const opsResetRetryAfterSeconds = 1500;

const tenantStatuses = ["Trial", "Active", "Suspended", "Closed"] as const;

/**
 * A fake of one dealer's `GET /ops/tenants/{tenantId}` and `POST /ops/tenants/{tenantId}/status`, with the server's rules
 * (OpsTenantListEndpoints.DetailAsync, OpsEndpoints.SetStatusAsync and platform.usp_SetTenantStatus). Requests for another id fall
 * through to the next handler (so two fakes can stand side by side; an unknown dealer needs its own 404 handler). A status
 * change needs a status name (any letter case) and a reason of 1 to 500 characters after trimming (400 with `errors`); a trial end
 * only with Trial and after the server's clock (400); a Closed dealer gets 409 `tenant-closed`; otherwise the change is stored
 * (the trial end kept for Trial, cleared for every other status) and answered 204. No `If-Match` is involved.
 *
 * The dealer's people, with the server's rules (OpsPeopleEndpoints, account recovery Task 2): `GET .../people` lists everyone by name
 * then id with only `{userId, displayName, state, isAdministrator, joined}` (never the address it keeps). The writes check in the
 * server's order: the fields first (reason 1 to 500 characters after trimming; for an invitation the dealer's own name and address
 * rules, `personRules`), then `answerPeopleWith` (standing in for the People lock: 503, or any other answer), a Closed dealer (409
 * `tenant-closed`), the person (404), the write's own refusals (409 `person-not-active`; already an administrator: 200
 * `{noticeSent: false, alreadyAdministrator: true}`; for an invitation 409 `person-address-in-use` (no `personId`), the address
 * compared trimmed and ignoring case, before 409 `conflict` without an administrator role; 409 `person-not-joined`), and last the reset limit (10 an hour with
 * `opsResetRetryAfterSeconds`, counted only for a reset that is made). `resendInvite` answers only for the fake's own people.
 */
export function fakeDealer(initial: TenantDetail, { now = () => fakeServerNow, statusDelay = 0, people: initialPeople }: FakeDealerOptions = {}): FakeDealer {
  let tenant = initial;
  let people: OpsPersonFixture[] =
    initialPeople ??
    initial.pendingAdministrators.map((pending) =>
      opsPerson({ userId: pending.userId, displayName: pending.displayName, state: "Invited", isAdministrator: true, joined: false }),
    );
  let peopleCount = 0;
  const peopleCalls: OpsPeopleCall[] = [];
  let peopleOverride: ((operation: OpsPeopleCall["operation"]) => Response | undefined | Promise<Response | undefined>) | undefined;
  let noticeFails = false;
  let invitationFails = false;
  let noAdministratorRole = false;
  let resets = 0;
  let nextUser = 1;
  let detailCount = 0;
  let override: (() => Response) | undefined;
  const statusBodies: StatusRequest[] = [];
  const same = (id: unknown) => typeof id === "string" && id.toLowerCase() === tenant.id.toLowerCase();
  const handlers: HttpHandler[] = [
    http.get("/ops/tenants/:tenantId", ({ params }) => {
      if (!same(params["tenantId"])) return undefined;
      detailCount += 1;
      return HttpResponse.json(tenant);
    }),
    http.post("/ops/tenants/:tenantId/status", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = (await request.json()) as StatusRequest;
      statusBodies.push(body);
      if (statusDelay > 0) await new Promise((resolve) => setTimeout(resolve, statusDelay));
      if (override !== undefined) return override();
      const errors: Record<string, string> = {};
      const status = tenantStatuses.find((s) => s.toLowerCase() === (body.status ?? "").trim().toLowerCase());
      if (status === undefined) errors["status"] = "Required: Trial, Active, Suspended or Closed.";
      const reason = (body.reason ?? "").trim();
      if (reason.length === 0 || reason.length > 500) errors["reason"] = "Required, 1 to 500 characters.";
      const trialEndsAt = body.trialEndsAt ?? null;
      if (trialEndsAt !== null) {
        if (status !== "Trial") errors["trialEndsAt"] = "Only with status Trial.";
        else if (new Date(trialEndsAt).getTime() <= now().getTime()) errors["trialEndsAt"] = "Must be in the future.";
      }
      if (Object.keys(errors).length > 0) {
        const detail = "One or more fields are invalid.";
        return problemResponse(400, "validation-failed", "The request is not valid.", { detail, errors });
      }
      if (tenant.status === "Closed") {
        return problemResponse(409, "tenant-closed", "The tenant is closed.", { detail: "A closed tenant's status cannot change." });
      }
      tenant = { ...tenant, status: status ?? tenant.status, trialEndsAt: status === "Trial" ? trialEndsAt : null };
      return new HttpResponse(null, { status: 204 });
    }),
  ];
  // ------------------------------------------------------------------ people (OpsPeopleEndpoints, and resendInvite)

  const readBody = async (request: Request): Promise<Record<string, unknown> | undefined> => {
    try {
      const body: unknown = await request.json();
      return typeof body === "object" && body !== null ? (body as Record<string, unknown>) : undefined;
    } catch {
      return undefined;
    }
  };
  const textOf = (value: unknown) => (typeof value === "string" ? value : "");
  const invalid = (errors: Record<string, string>) =>
    problemResponse(400, "validation-failed", "The request is not valid.", { detail: "One or more fields are invalid.", errors });
  const reasonError = (body: Record<string, unknown> | undefined, errors: Record<string, string>) => {
    const reason = textOf(body?.["reason"]).trim();
    if (reason.length === 0 || reason.length > 500) errors["reason"] = "Required, 1 to 500 characters.";
  };
  /** Inside the People lock: unknown dealer 404 (the handler only answers this dealer), Closed 409. */
  const tenantRefusal = () =>
    tenant.status === "Closed"
      ? problemResponse(409, "tenant-closed", "The tenant is closed.", { detail: "A closed dealership can only be viewed, never changed." })
      : undefined;
  const personNotFound = () => problemResponse(404, "not-found", "The person was not found.");
  const findPerson = (id: unknown) => people.find((p) => typeof id === "string" && p.userId.toLowerCase() === id.toLowerCase());
  const replace = (next: OpsPersonFixture) => {
    people = people.map((p) => (p.userId === next.userId ? next : p));
  };
  const takeNotice = () => {
    const sent = !noticeFails;
    noticeFails = false;
    return sent;
  };
  const takeInvitation = () => {
    const sent = !invitationFails;
    invitationFails = false;
    return sent;
  };
  const sorted = () =>
    [...people].sort((a, b) => a.displayName.localeCompare(b.displayName, "en") || a.userId.localeCompare(b.userId));
  const record = async (operation: OpsPeopleCall["operation"], userId: unknown, request: Request) => {
    const body = operation === "resend" ? undefined : await readBody(request);
    peopleCalls.push({ operation, userId: typeof userId === "string" ? userId : undefined, body });
    return body;
  };

  handlers.push(
    http.get("/ops/tenants/:tenantId/people", ({ params }) => {
      if (!same(params["tenantId"])) return undefined;
      peopleCount += 1;
      // Only these fields: never the address.
      return HttpResponse.json(
        sorted().map(({ userId, displayName, state, isAdministrator, joined }) => ({ userId, displayName, state, isAdministrator, joined })),
      );
    }),
    http.post("/ops/tenants/:tenantId/people/:userId/administrator", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = await record("make", params["userId"], request);
      const errors: Record<string, string> = {};
      reasonError(body, errors);
      if (Object.keys(errors).length > 0) return invalid(errors);
      const overridden = await peopleOverride?.("make");
      if (overridden !== undefined) return overridden;
      const closed = tenantRefusal();
      if (closed !== undefined) return closed;
      const person = findPerson(params["userId"]);
      if (person === undefined) return personNotFound();
      if (person.state !== "Active") {
        return problemResponse(409, "person-not-active", "This person is not active.", {
          detail: "Only an Active person can be made an administrator. Invite a new administrator instead.",
        });
      }
      if (person.isAdministrator) return HttpResponse.json({ noticeSent: false, alreadyAdministrator: true });
      if (noAdministratorRole) return problemResponse(409, "conflict", "This dealership has no administrator role.");
      replace({ ...person, isAdministrator: true });
      return HttpResponse.json({ noticeSent: takeNotice(), alreadyAdministrator: false });
    }),
    http.post("/ops/tenants/:tenantId/administrators", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = await record("invite", undefined, request);
      const errors: Record<string, string> = {};
      const emailError = emailProblem(textOf(body?.["email"]));
      if (emailError !== undefined) errors["email"] = emailError;
      const nameError = nameProblem(textOf(body?.["displayName"]));
      if (nameError !== undefined) errors["displayName"] = nameError;
      reasonError(body, errors);
      if (Object.keys(errors).length > 0) return invalid(errors);
      const overridden = await peopleOverride?.("invite");
      if (overridden !== undefined) return overridden;
      const closed = tenantRefusal();
      if (closed !== undefined) return closed;
      const email = serverTrim(textOf(body?.["email"]));
      const taken = people.find((p) => p.email.toLowerCase() === email.toLowerCase());
      if (taken !== undefined) {
        // Never `personId` on the staff side (the dealer's own invite keeps it): staff are not told who has the address.
        return problemResponse(409, "person-address-in-use", "Someone at this dealership already has this address.");
      }
      if (noAdministratorRole) return problemResponse(409, "conflict", "This dealership has no administrator role.");
      const userId = `00000000-0000-4000-a000-${(0xf00 + nextUser).toString(16).padStart(12, "0")}`;
      nextUser += 1;
      people = [...people, { userId, displayName: serverTrim(textOf(body?.["displayName"])), email, state: "Invited", isAdministrator: true, joined: false }];
      return HttpResponse.json({ userId, invitationSent: takeInvitation() }, { status: 201 });
    }),
    http.post("/ops/tenants/:tenantId/people/:userId/two-factor-reset", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = await record("reset", params["userId"], request);
      const errors: Record<string, string> = {};
      reasonError(body, errors);
      if (Object.keys(errors).length > 0) return invalid(errors);
      const overridden = await peopleOverride?.("reset");
      if (overridden !== undefined) return overridden;
      const closed = tenantRefusal();
      if (closed !== undefined) return closed;
      const person = findPerson(params["userId"]);
      if (person === undefined) return personNotFound();
      if (!person.joined) {
        return problemResponse(409, "person-not-joined", "This person has not joined yet.", {
          detail: "Only a person who has joined has two-factor to reset.",
        });
      }
      // Counted after every refusal (spec R10), shared with the dealer's own resets.
      if (resets >= opsResetLimit) {
        return problemResponse(429, "rate-limited", "Too many two-factor resets.", {}, { "Retry-After": String(opsResetRetryAfterSeconds) });
      }
      resets += 1;
      return HttpResponse.json({ noticeSent: takeNotice() });
    }),
    http.post("/ops/tenants/:tenantId/users/:userId/invite", async ({ params, request }) => {
      // Only for the fake's own people: a test with its own resend handler for someone else (the new-dealer page) keeps it.
      if (!same(params["tenantId"]) || findPerson(params["userId"]) === undefined) return undefined;
      await record("resend", params["userId"], request);
      const overridden = await peopleOverride?.("resend");
      if (overridden !== undefined) return overridden;
      const closed = tenantRefusal();
      if (closed !== undefined) return closed;
      const person = findPerson(params["userId"]);
      if (person === undefined) return personNotFound();
      if (person.joined || person.state !== "Invited") return problemResponse(409, "conflict", "The user is not awaiting an invite.");
      if (!takeInvitation()) return problemResponse(502, "invite-email-failed", "The invite email could not be sent.");
      return new HttpResponse(null, { status: 204 });
    }),
  );

  return {
    handlers,
    detailRequests: () => detailCount,
    statusBodies,
    current: () => tenant,
    setTenant: (next) => {
      tenant = next;
    },
    answerStatusWith: (respond) => {
      override = respond;
    },
    people: () => people,
    setPeople: (next) => {
      people = next;
    },
    peopleRequests: () => peopleCount,
    peopleCalls,
    answerPeopleWith: (respond) => {
      peopleOverride = respond;
    },
    failNextNotice: () => {
      noticeFails = true;
    },
    failNextInvitation: () => {
      invitationFails = true;
    },
    setNoAdministratorRole: (none) => {
      noAdministratorRole = none;
    },
    spendResets: (n) => {
      resets += n;
    },
  };
}
