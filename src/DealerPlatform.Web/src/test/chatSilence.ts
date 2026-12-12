import { expect, onTestFinished } from "vitest";
import { server } from "./server";

/**
 * Every request to an `/api/chat` path the mock API received in the current test, as "METHOD /path" (never a query string, header or
 * body), whichever handler answered it (the defaults in `handlers/index.ts`, a test's own, or none). The default chat handlers answer
 * quietly so that tests not about chat can render the dealership areas; where chat must be silent (staff, "view as"), this makes a stray
 * request loud again.
 */
const seen: string[] = [];

server.events.on("request:start", ({ request }) => {
  const path = new URL(request.url).pathname;
  if (path === "/api/chat" || path.toLowerCase().startsWith("/api/chat/")) seen.push(`${request.method} ${path}`);
});

/** The chat requests of the current test so far. */
export function chatRequests(): readonly string[] {
  return [...seen];
}

/** Fails if any chat request has been made in the current test. */
export function expectNoChatRequests(): void {
  expect(chatRequests(), "No request to /api/chat may be made here").toEqual([]);
}

/** For a test (or every test of a file, from `beforeEach`) where chat must be silent: checked once the test has finished. */
export function declareNoChat(): void {
  onTestFinished(() => {
    expectNoChatRequests();
  });
}

/** For `setup.ts`, before each test. */
export function resetChatRequests(): void {
  seen.length = 0;
}
