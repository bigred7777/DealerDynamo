import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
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

export interface FakeDealerOptions {
  /** The server's clock, for the "trial end must be in the future" rule. Default `fakeServerNow`. */
  now?: () => Date;
  /** Milliseconds to wait before answering a status change. Default 0. */
  statusDelay?: number;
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
}

const tenantStatuses = ["Trial", "Active", "Suspended", "Closed"] as const;

/**
 * A fake of one dealer's `GET /ops/tenants/{tenantId}` and `POST /ops/tenants/{tenantId}/status`, with the server's rules
 * (OpsTenantListEndpoints.DetailAsync, OpsEndpoints.SetStatusAsync and platform.usp_SetTenantStatus). Requests for another id fall
 * through to the next handler (so two fakes can stand side by side; an unknown dealer needs its own 404 handler). A status
 * change needs a status name (any letter case) and a reason of 1 to 500 characters after trimming (400 with `errors`); a trial end
 * only with Trial and after the server's clock (400); a Closed dealer gets 409 `tenant-closed`; otherwise the change is stored
 * (the trial end kept for Trial, cleared for every other status) and answered 204. No `If-Match` is involved.
 */
export function fakeDealer(initial: TenantDetail, { now = () => fakeServerNow, statusDelay = 0 }: FakeDealerOptions = {}): FakeDealer {
  let tenant = initial;
  let detailCount = 0;
  let override: (() => Response) | undefined;
  const statusBodies: StatusRequest[] = [];
  const same = (id: unknown) => typeof id === "string" && id.toLowerCase() === tenant.id.toLowerCase();
  const handlers = [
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
  };
}
