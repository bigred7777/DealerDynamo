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
 * the dealer list end up there. The chat reads and status answer likewise for the dealership areas. A test about the list uses `fakeTenantList` from `src/test/fixtures/tenants`.
 */
export const handlers = [
  http.get("/api/account/antiforgery", () => HttpResponse.json({ token: testAntiforgeryToken })),
  http.get("/ops/tenants", () => HttpResponse.json({ total: 0, items: [] })),
  // The dealership areas (/chat, and /admin with its chat entry) read the unread summary and the colleague list and send the user's
  // status: nothing to chat about, by default. A test about chat uses `fakeChatServer` from `src/test/fixtures/chat`. Every chat request
  // is recorded however it is answered (`src/test/chatSilence`): where chat must be silent, `declareNoChat()` fails the test on any.
  http.get("/api/chat/summary", () => HttpResponse.json({ colleaguesUnread: 0, supportUnread: null })),
  http.get("/api/chat/colleagues", () => HttpResponse.json([])),
  http.put("/api/chat/presence", () => new HttpResponse(null, { status: 204 })),
  http.delete("/api/chat/presence", () => new HttpResponse(null, { status: 204 })),
  // The staff menu's "Dealer chat" count reads the inbox on every staff page: nobody waiting, by default. A test about staff chat uses
  // `staffChat` from `src/test/staffChat`.
  http.get("/ops/chat/inbox", () => HttpResponse.json({ waiting: 0, items: [] })),
];
