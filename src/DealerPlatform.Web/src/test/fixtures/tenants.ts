import { http, HttpResponse } from "msw";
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
