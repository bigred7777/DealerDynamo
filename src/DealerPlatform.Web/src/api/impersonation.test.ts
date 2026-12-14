import { http, HttpResponse } from "msw";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { server } from "../test/server";
import { api, clientForTests } from "./client";
import {
  checkImpersonationHeaders,
  impersonateTenantHeader,
  impersonationHeaderAllowList,
  impersonationHeaders,
  impersonationSessionHeader,
  ImpersonationHeaderError,
  isImpersonationAllowed,
} from "./impersonation";

const tenantId = "00000000-0000-4000-8000-00000000d001";
const sessionId = "00000000-0000-4000-8000-00000000e001";
const connectionId = "00000000-0000-4000-8000-00000000c0c1";
const both = impersonationHeaders(tenantId, sessionId);

/** Every request that reached the mock network, as "METHOD /path", and the impersonation headers it carried. */
function recordNetwork(): { seen: { request: string; tenant: string | null; session: string | null }[] } {
  const seen: { request: string; tenant: string | null; session: string | null }[] = [];
  const listener = ({ request }: { request: Request }) => {
    seen.push({
      request: `${request.method} ${new URL(request.url).pathname}`,
      tenant: request.headers.get(impersonateTenantHeader),
      session: request.headers.get(impersonationSessionHeader),
    });
  };
  beforeEach(() => {
    seen.length = 0;
    server.events.on("request:start", listener);
  });
  afterEach(() => {
    server.events.removeListener("request:start", listener);
  });
  return { seen };
}

/** Calls the client the way a mistaken screen would: the headers in `params.header`, on an operation that does not document them. */
type Call = (header: Record<string, string>) => Promise<unknown>;
const untyped = api as unknown as Record<"GET" | "PUT" | "POST" | "DELETE", (url: string, init: object) => Promise<unknown>>;

const refused: [string, Call][] = [
  [
    "the key write",
    (header) =>
      untyped.PUT("/api/admin/connections/{connectionId}/secret", {
        params: { path: { connectionId }, header: { ...header, "If-Match": '"AAAA"' } },
        body: { credentials: { twilioAuthToken: "test-token-not-real" } },
      }),
  ],
  [
    "the clear",
    (header) =>
      untyped.DELETE("/api/settings/{key}", {
        params: { path: { key: "QuietHoursStart" }, query: { rooftopId: tenantId }, header: { ...header, "If-Match": '"AAAA"' } },
      }),
  ],
  ["the dealer list (/ops)", (header) => untyped.GET("/ops/tenants", { params: { header } })],
  [
    "starting a session (/ops)",
    (header) => untyped.POST("/ops/tenants/{tenantId}/impersonation", { params: { path: { tenantId }, header }, body: { reason: "Test" } }),
  ],
  ["the staff settings list (/ops)", (header) => untyped.GET("/ops/tenants/{tenantId}/settings", { params: { path: { tenantId }, header } })],
  ["who am I (/api/me)", (header) => untyped.GET("/api/me", { params: { header } })],
  ["sign-out (/api/account/logout)", (header) => untyped.POST("/api/account/logout", { params: { header } })],
];

describe("the impersonation header allow-list", () => {
  const network = recordNetwork();

  it.each(refused)("Impersonation_headers_are_refused_outside_the_allow_list: %s", async (_, call) => {
    await expect(call(both)).rejects.toBeInstanceOf(ImpersonationHeaderError);
    // Any casing of the names is the same header.
    await expect(call({ "x-impersonate-tenant": tenantId, "X-IMPERSONATION-SESSION": sessionId })).rejects.toBeInstanceOf(ImpersonationHeaderError);
    // Nothing reached the network: not the request, not even an antiforgery token request for a write.
    expect(network.seen).toEqual([]);
  });

  it("Impersonation_headers_are_refused_outside_the_allow_list: through the headers option of the tests' client", async () => {
    const client = clientForTests();
    await expect(client.GET("/ops/tenants", { headers: both })).rejects.toBeInstanceOf(ImpersonationHeaderError);
    expect(network.seen).toEqual([]);
  });

  it("Impersonation_headers_are_refused_outside_the_allow_list: added by a middleware after the antiforgery one", async () => {
    const client = clientForTests();
    const addHeaders = {
      onRequest({ request }: { request: Request }) {
        const changed = new Request(request);
        changed.headers.set(impersonateTenantHeader, tenantId);
        changed.headers.set(impersonationSessionHeader, sessionId);
        return changed;
      },
    };
    await expect(client.GET("/api/me", { middleware: [addHeaders] })).rejects.toBeInstanceOf(ImpersonationHeaderError);
    expect(network.seen).toEqual([]);
  });

  it("Impersonation_headers_are_refused_outside_the_allow_list: an address that leaves the page's origin", async () => {
    const client = clientForTests();
    const elsewhere = {
      onRequest({ request }: { request: Request }) {
        return new Request("https://other.example.com/api/admin/overview", { headers: request.headers });
      },
    };
    await expect(client.GET("/api/admin/overview", { params: { header: both }, middleware: [elsewhere] })).rejects.toBeInstanceOf(ImpersonationHeaderError);
    expect(network.seen).toEqual([]);
  });

  it.each([
    ["a key of ..", ".."],
    ["a key of %2e%2e", "%2e%2e"],
    ["a key with a slash", "QuietHours/Start"],
    ["an empty key", ""],
  ])("Impersonation_headers_are_refused_outside_the_allow_list: PUT /api/settings/{key} with %s", async (_, key) => {
    const write = api.PUT("/api/settings/{key}", { params: { path: { key }, header: both }, body: { value: "09:00" } });
    await expect(write).rejects.toBeInstanceOf(ImpersonationHeaderError);
    expect(network.seen).toEqual([]);
  });

  it("One_header_without_the_other_is_refused", async () => {
    const onlyTenant = { [impersonateTenantHeader]: tenantId };
    const onlySession = { [impersonationSessionHeader]: sessionId };
    await expect(untyped.GET("/api/admin/overview", { params: { header: onlyTenant } })).rejects.toBeInstanceOf(ImpersonationHeaderError);
    await expect(untyped.GET("/api/settings", { params: { header: onlySession } })).rejects.toBeInstanceOf(ImpersonationHeaderError);
    await expect(
      untyped.PUT("/api/settings/{key}", { params: { path: { key: "QuietHoursStart" }, header: onlySession }, body: { value: "09:00" } }),
    ).rejects.toBeInstanceOf(ImpersonationHeaderError);
    expect(network.seen).toEqual([]);
  });

  it("Empty_or_joined_header_values_are_refused", async () => {
    for (const header of [
      { ...both, [impersonationSessionHeader]: "" },
      { ...both, [impersonationSessionHeader]: "   " },
      { ...both, [impersonateTenantHeader]: `${tenantId}, ${tenantId}` },
    ]) {
      await expect(untyped.GET("/api/admin/overview", { params: { header } })).rejects.toBeInstanceOf(ImpersonationHeaderError);
    }
    expect(network.seen).toEqual([]);
  });

  it("Allowed_requests_carry_both_headers_to_the_network", async () => {
    server.use(
      http.get("/api/admin/usage", () => HttpResponse.json([])),
      http.put("/api/settings/:key", () => new HttpResponse(null, { status: 204, headers: { ETag: '"AAAB"' } })),
    );
    const read = await api.GET("/api/admin/usage", { params: { query: { rooftopId: tenantId }, header: both } });
    const write = await api.PUT("/api/settings/{key}", { params: { path: { key: "sms.enabled" }, header: both }, body: { value: "true" } });
    expect(read.response.status).toBe(200);
    expect(write.response.status).toBe(204);
    expect(network.seen).toEqual([
      { request: "GET /api/admin/usage", tenant: tenantId, session: sessionId },
      { request: "GET /api/account/antiforgery", tenant: null, session: null },
      { request: "PUT /api/settings/sms.enabled", tenant: tenantId, session: sessionId },
    ]);
  });

  it("The_error_never_names_a_header_value", async () => {
    const error: unknown = await untyped.GET("/api/me", { params: { header: both } }).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ImpersonationHeaderError);
    expect(String(error)).not.toContain(sessionId);
    expect(String(error)).not.toContain(tenantId);
  });
});

describe("checkImpersonationHeaders on a final request", () => {
  const origin = globalThis.location.origin;
  const request = (method: string, address: string) => new Request(new URL(address, origin), { method, headers: both });

  it.each([
    ["GET", "/api/admin/overview"],
    ["GET", "/api/admin/usage?rooftopId=00000000-0000-4000-8000-0000000000c1"],
    ["GET", "/api/admin/history?take=200"],
    ["GET", "/api/settings?rooftopId=00000000-0000-4000-8000-0000000000c1"],
    ["PUT", "/api/settings/sms.enabled"],
    ["PUT", "/api/settings/QuietHoursStart"],
  ])("lets %s %s through", (method, address) => {
    expect(() => {
      checkImpersonationHeaders(request(method, address), origin);
    }).not.toThrow();
  });

  it.each([
    ["a trailing slash", "GET", "/api/settings/"],
    ["upper-case segments", "GET", "/API/ADMIN/OVERVIEW"],
    ["one upper-case segment", "GET", "/api/Settings"],
    ["an extra segment", "GET", "/api/admin/overview/x"],
    ["an encoded slash in a key", "PUT", "/api/settings/a%2Fb"],
    ["a dot segment, normalized away", "PUT", "/api/settings/.."],
    ["the wrong method", "POST", "/api/settings/sms.enabled"],
    ["HEAD", "HEAD", "/api/admin/overview"],
    ["the clear", "DELETE", "/api/settings/sms.enabled"],
    ["the key write", "PUT", "/api/admin/connections/00000000-0000-4000-8000-00000000c0c1/secret"],
    ["an /ops route", "GET", "/ops/tenants"],
  ])("refuses %s", (_, method, address) => {
    expect(() => {
      checkImpersonationHeaders(request(method, address), origin);
    }).toThrow(ImpersonationHeaderError);
  });

  it("refuses an absolute address on another origin", () => {
    const elsewhere = new Request("https://other.example.com/api/admin/overview", { headers: both });
    expect(() => {
      checkImpersonationHeaders(elsewhere, origin);
    }).toThrow(ImpersonationHeaderError);
  });

  it("lets a request with neither header through, wherever it goes", () => {
    expect(() => {
      checkImpersonationHeaders(new Request(new URL("/ops/tenants", origin)), origin);
    }).not.toThrow();
  });

  it("knows exactly the twelve operations", () => {
    expect(impersonationHeaderAllowList).toHaveLength(12);
    expect(isImpersonationAllowed("PUT", "/api/settings/x")).toBe(true);
    expect(isImpersonationAllowed("DELETE", "/api/settings/x")).toBe(false);
  });

  it("allows the two People reads and none of the six People writes", () => {
    const id = "00000000-0000-4000-8000-0000000f0001";
    expect(isImpersonationAllowed("GET", "/api/admin/people")).toBe(true);
    expect(isImpersonationAllowed("GET", "/api/admin/people/options")).toBe(true);
    expect(isImpersonationAllowed("POST", "/api/admin/people")).toBe(false);
    expect(isImpersonationAllowed("PUT", `/api/admin/people/${id}`)).toBe(false);
    expect(isImpersonationAllowed("POST", `/api/admin/people/${id}/invitation`)).toBe(false);
    expect(isImpersonationAllowed("POST", `/api/admin/people/${id}/deactivate`)).toBe(false);
    expect(isImpersonationAllowed("POST", `/api/admin/people/${id}/reactivate`)).toBe(false);
    expect(isImpersonationAllowed("POST", `/api/admin/people/${id}/two-factor-reset`)).toBe(false);
    // There is no read of one person: the list carries everything.
    expect(isImpersonationAllowed("GET", `/api/admin/people/${id}`)).toBe(false);
  });
});
