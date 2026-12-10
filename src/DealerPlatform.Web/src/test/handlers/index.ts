import { http, HttpResponse } from "msw";

/** The token every test gets from the default antiforgery handler. Obviously fake. */
export const testAntiforgeryToken = "test-antiforgery-token";

/** A problem type URI as the API writes it (https://dealer-platform/errors/{slug}). */
export function testProblemType(slug: string): string {
  return `https://dealer-platform/errors/${slug}`;
}

/** An RFC 9457 problem response like the API's (application/problem+json). */
export function problemResponse(
  status: number,
  slug: string,
  title: string,
  extensions: Record<string, unknown> = {},
  headers: Record<string, string> = {},
): HttpResponse<string> {
  return new HttpResponse(JSON.stringify({ type: testProblemType(slug), title, status, ...extensions }), {
    status,
    headers: { "Content-Type": "application/problem+json", ...headers },
  });
}

/**
 * The default handlers every test starts with; a test adds its own with `server.use(...)`, which win over these.
 *
 * `GET /ops/tenants` answers an empty list because `/dealers` (the staff start page) loads it, and many tests that are not about
 * the dealer list end up there. A test about the list uses `fakeTenantList` from `src/test/fixtures/tenants`.
 */
export const handlers = [
  http.get("/api/account/antiforgery", () => HttpResponse.json({ token: testAntiforgeryToken })),
  http.get("/ops/tenants", () => HttpResponse.json({ total: 0, items: [] })),
];
