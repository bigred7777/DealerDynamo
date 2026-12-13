import { expect, onTestFinished } from "vitest";
import { server } from "./server";

/**
 * Every request to an `/api/chat` path the mock API received in the current test, as "METHOD /path" (never a query string, header or
 * body), whichever handler answered it (the defaults in `handlers/index.ts`, a test's own, or none). The default chat handlers answer
 * quietly so that tests not about chat can render the dealership areas; where chat must be silent (staff, "view as"), this makes a stray
 * request loud again.
 */
const seen: string[] = [];
/**
 * The same for the staff console's chat paths: `/ops/chat/...` (the inbox) and `/ops/tenants/{id}/chat/...` (a conversation), counted
 * only while `opsWhen` holds (for example while the app's address is under `/view-as`), when a test set one.
 */
const seenOps: string[] = [];
let opsWhen: (() => boolean) | undefined;

const opsChat = /^\/ops\/(chat(\/|$)|tenants\/[^/]+\/chat(\/|$))/;

server.events.on("request:start", ({ request }) => {
  const path = new URL(request.url).pathname;
  const lower = path.toLowerCase();
  if (lower === "/api/chat" || lower.startsWith("/api/chat/")) seen.push(`${request.method} ${path}`);
  if (opsChat.test(lower) && (opsWhen === undefined || opsWhen())) seenOps.push(`${request.method} ${path}`);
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

/** The staff console's chat requests of the current test so far. */
export function opsChatRequests(): readonly string[] {
  return [...seenOps];
}

/** Fails if any request to the staff console's chat paths has been made in the current test. */
export function expectNoOpsChatRequests(): void {
  expect(opsChatRequests(), "No request to /ops/chat or /ops/tenants/{id}/chat may be made here").toEqual([]);
}

/**
 * For a test (or every test of a file, from `beforeEach`) where the staff console's chat must be silent too (staff viewing as a dealer:
 * the inbox count and the conversations are not read there): checked once the test has finished. With `when`, only requests made while
 * it returns true count (asked at the moment each request starts), so a test may pass through other staff pages, where the menu reads
 * the inbox, on its way.
 */
export function declareNoOpsChat(when?: () => boolean): void {
  opsWhen = when;
  onTestFinished(() => {
    expectNoOpsChatRequests();
  });
}

/** For `setup.ts`, before each test. */
export function resetChatRequests(): void {
  seen.length = 0;
  seenOps.length = 0;
  opsWhen = undefined;
}
