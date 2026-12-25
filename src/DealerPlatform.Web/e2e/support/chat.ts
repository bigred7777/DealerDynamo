import { randomBytes } from "node:crypto";
import { expect, type BrowserContext, type Locator, type Page, type WebSocket as PlaywrightSocket, type WebSocketRoute } from "@playwright/test";
import { expectNoAxeViolations, scrollsSideways } from "./axe";

/**
 * Chat plan Task 10: helpers for the chat end-to-end spec. Message bodies are always made-up text that says it is a test; nothing here
 * logs or keeps a message, a token or a session id.
 */

/** Escapes `text` for use inside a regular expression. */
export function escapeRegExp(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

/**
 * A name made of visible words and a visually hidden part, as Chrome computes it: the hidden part is positioned, so Chrome may pad it
 * with a space (seen with "View as dealer admin , {dealer}"). `"Chat"` and `"1 unread"` match "Chat 1 unread" and "Chat  1 unread".
 */
export function withHiddenPart(visible: string, hidden: string): RegExp {
  return new RegExp(`^${escapeRegExp(visible)}\\s*${escapeRegExp(hidden)}$`);
}

/** The menu's "Chat" link (administration area), with any count. */
export function adminChatLink(page: Page): Locator {
  return page.getByRole("navigation", { name: "Main menu" }).getByRole("link", { name: /^Chat(\s*\d+ unread)?$/ });
}

/** The staff menu's "Dealer chat" link, with any count. */
export function dealerChatLink(page: Page): Locator {
  return page.getByRole("navigation", { name: "Main menu" }).getByRole("link", { name: /^Dealer chat(\s*\d+ dealerships? waiting)?$/ });
}

/** The conversation's message log. */
export function messageLog(page: Page): Locator {
  return page.getByRole("log", { name: "Messages" });
}

/** The message in the log whose text holds `body`. */
export function messageWith(page: Page, body: string): Locator {
  return messageLog(page).getByRole("listitem").filter({ hasText: body });
}

/** A short id for this run's message bodies. */
export function runId(): string {
  return randomBytes(3).toString("hex");
}

/**
 * Marks the page's window so a later check can tell the page was not reloaded (a reload, or a full navigation, starts a new window
 * object without the mark). Returns the mark.
 */
export async function markWindow(page: Page): Promise<string> {
  const mark = randomBytes(6).toString("hex");
  await page.evaluate((value: string) => {
    (globalThis as unknown as { e2eNoReload?: string }).e2eNoReload = value;
  }, mark);
  return mark;
}

/** Fails unless the window still carries `mark`: nothing reloaded the page since `markWindow`. */
export async function expectSameWindow(page: Page, mark: string, what: string): Promise<void> {
  const now = await page.evaluate(() => (globalThis as unknown as { e2eNoReload?: string }).e2eNoReload ?? null);
  expect(now, `${what}: the page was not reloaded`).toBe(mark);
}

const openSockets = new WeakMap<Page, Set<PlaywrightSocket>>();

/**
 * Every WebSocket the page opened, each with the document it belongs to (counted up by each new document the main frame loads: a
 * navigation request of the main frame). A document that is replaced takes its sockets with it, but Playwright does not always report
 * those closed, so they are told apart by their document.
 */
const pageSockets = new WeakMap<Page, { document: number; sockets: { socket: PlaywrightSocket; document: number }[] }>();

/** Keeps the page's open WebSockets known (call once, right after the page is created, before it connects). */
export function watchSockets(page: Page): void {
  const set = new Set<PlaywrightSocket>();
  openSockets.set(page, set);
  const all = { document: 0, sockets: [] as { socket: PlaywrightSocket; document: number }[] };
  pageSockets.set(page, all);
  page.on("request", (request) => {
    if (request.isNavigationRequest() && request.frame() === page.mainFrame()) all.document += 1;
  });
  page.on("websocket", (socket) => {
    set.add(socket);
    all.sockets.push({ socket, document: all.document });
    socket.on("close", () => set.delete(socket));
  });
}

/**
 * The WebSockets to `hubPath` that the page's current document opened (since `watchSockets`): how many there were, and how many are not
 * closed yet. Sockets of earlier documents went with their document.
 */
export function hubSockets(page: Page, hubPath: string): { opened: number; open: number } {
  const all = pageSockets.get(page);
  if (all === undefined) throw new Error("watchSockets was not called for this page.");
  const current = all.sockets.filter((s) => s.document === all.document && new URL(s.socket.url()).pathname === hubPath);
  return { opened: current.length, open: current.filter((s) => !s.socket.isClosed()).length };
}

/**
 * Whether `payload` (one WebSocket frame: SignalR JSON messages, each ending in the record separator) holds a push to one of `targets`
 * (`chat`; `notify` or `assigned` for the CRM) whose first argument is `type`.
 */
function holdsPush(payload: string, targets: readonly string[], type: string): boolean {
  return payload
    .split("\u001e")
    .filter((part) => part.trim() !== "")
    .some((part) => {
      try {
        const message = JSON.parse(part) as { target?: unknown; arguments?: unknown };
        return typeof message.target === "string" && targets.includes(message.target) && Array.isArray(message.arguments) && message.arguments[0] === type;
      } catch {
        return false;
      }
    });
}

/** A watch for one push, started before the action that should cause it (see `watchChatPush`). */
export interface ChatPushWatch {
  /** Waits for the push; fails, naming the hub and the type, if it did not come in time. */
  received(): Promise<void>;
}

/**
 * Watches the hub at `hubPath` for the first `chat` push of `type` (`message` on the dealership hub, `support` on the staff hub) from
 * now on: proof that a change came from a push, not from a read of the page's own (a `presence` push, for example, does not count).
 * Watches the sockets already open (`watchSockets`) and any opened meanwhile. Never rejects by itself: `received()` reports a timeout.
 */
export function watchChatPush(page: Page, hubPath: string, type: "message" | "support", timeout = 15_000): ChatPushWatch {
  return watchHubPush(page, hubPath, ["chat"], type, timeout, "chat push");
}

/**
 * Watches the hub at `hubPath` for the first push to one of `targets` whose type is `type` (for the CRM: `notify` or `assigned` with
 * `crm.lead.assigned`, `crm.message.received` and so on), from now on, as `watchChatPush` does.
 */
export function watchHubPush(page: Page, hubPath: string, targets: readonly string[], type: string, timeout = 15_000, what = "push"): ChatPushWatch {
  const watched = new Set<PlaywrightSocket>();
  let timer: ReturnType<typeof setTimeout> | undefined;
  const outcome = new Promise<boolean>((resolve) => {
    const onFrame = (frame: { payload: string | Buffer }) => {
      const text = typeof frame.payload === "string" ? frame.payload : frame.payload.toString("utf8");
      if (!holdsPush(text, targets, type)) return;
      cleanup();
      resolve(true);
    };
    const watch = (socket: PlaywrightSocket) => {
      if (new URL(socket.url()).pathname !== hubPath || watched.has(socket)) return;
      watched.add(socket);
      socket.on("framereceived", onFrame);
    };
    function cleanup() {
      if (timer !== undefined) clearTimeout(timer);
      page.off("websocket", watch);
      for (const socket of watched) socket.off("framereceived", onFrame);
    }
    timer = setTimeout(() => {
      cleanup();
      resolve(false);
    }, timeout);
    page.on("websocket", watch);
    for (const socket of openSockets.get(page) ?? []) watch(socket);
  });
  return {
    received: async () => {
      expect(await outcome, `a "${type}" ${what} on ${hubPath} within ${String(timeout)} ms`).toBe(true);
    },
  };
}

/**
 * Counts every push to one of `targets` of `type` on the hub at `hubPath` from now on, for a push that must not come: start it before the
 * action, and read the count once a push the server sends later or at the same time has been heard.
 */
export function countHubPushes(page: Page, hubPath: string, targets: readonly string[], type: string): () => number {
  let count = 0;
  const watch = (socket: PlaywrightSocket) => {
    if (new URL(socket.url()).pathname !== hubPath) return;
    socket.on("framereceived", (frame) => {
      if (holdsPush(typeof frame.payload === "string" ? frame.payload : frame.payload.toString("utf8"), targets, type)) count += 1;
    });
  };
  page.on("websocket", watch);
  for (const socket of openSockets.get(page) ?? []) watch(socket);
  return () => count;
}

/**
 * Opens `address` on `page` and waits until the page's connection to the hub at `hubPath` has answered SignalR's handshake (an empty
 * JSON object), so a push expected right after the navigation cannot be missed because the connection was still being made. Returns
 * that connection.
 */
export async function gotoWithHub(page: Page, address: string, hubPath: string): Promise<PlaywrightSocket> {
  const socket = page.waitForEvent("websocket", { predicate: (ws) => new URL(ws.url()).pathname === hubPath, timeout: 30_000 });
  await page.goto(address);
  const connection = await socket;
  await connection.waitForEvent("framereceived", {
    predicate: (frame) => (typeof frame.payload === "string" ? frame.payload : frame.payload.toString("utf8")).startsWith("{}"),
    timeout: 30_000,
  });
  return connection;
}

/** Every request path and WebSocket path the page opens from now on, each with the page's address at that moment. */
export interface TrafficLog {
  requests: { path: string; at: string }[];
  sockets: { path: string; at: string }[];
  stop(): void;
}

export function logTraffic(page: Page): TrafficLog {
  const log: TrafficLog = { requests: [], sockets: [], stop: () => undefined };
  const at = () => new URL(page.url()).pathname;
  const onRequest = (request: { url(): string }) => {
    log.requests.push({ path: new URL(request.url()).pathname, at: at() });
  };
  const onSocket = (socket: { url(): string }) => {
    log.sockets.push({ path: new URL(socket.url()).pathname, at: at() });
  };
  page.on("request", onRequest);
  page.on("websocket", onSocket);
  log.stop = () => {
    page.off("request", onRequest);
    page.off("websocket", onSocket);
  };
  return log;
}

/** A hub connection that a test can drop and keep refused, then let through again (see `routeHub`). */
export interface HubSwitch {
  /** Closes every open connection to the hub and refuses new ones until `allow()`. */
  drop(): Promise<void>;
  allow(): void;
}

/**
 * Routes the context's WebSockets to `hubPath` through Playwright (done inside the page, so the real connection keeps the page's Origin
 * and sign-in cookie): passed through to the server until `drop()`, then refused until `allow()`. Install before the page connects.
 */
export async function routeHub(context: BrowserContext, hubPath: string): Promise<HubSwitch> {
  let refusing = false;
  const open: { page: WebSocketRoute; server: WebSocketRoute }[] = [];
  await context.routeWebSocket(new RegExp(`${escapeRegExp(hubPath)}(\\?|$)`), (ws) => {
    if (refusing) {
      void ws.close({ code: 1011, reason: "Refused by the end-to-end test" });
      return;
    }
    open.push({ page: ws, server: ws.connectToServer() });
  });
  return {
    drop: async () => {
      refusing = true;
      for (const pair of open.splice(0)) {
        await pair.server.close().catch(() => undefined);
        await pair.page.close({ code: 1011, reason: "Dropped by the end-to-end test" }).catch(() => undefined);
      }
    },
    allow: () => {
      refusing = false;
    },
  };
}

/** Whether `target` has focus now (no waiting). */
async function isFocused(target: Locator): Promise<boolean> {
  try {
    await expect(target).toBeFocused({ timeout: 1 });
    return true;
  } catch {
    return false;
  }
}

/** Presses Tab (or Shift+Tab) until `target` has focus, at most `limit` times: the way a keyboard user reaches a control. */
export async function tabTo(page: Page, target: Locator, { backward = false, limit = 60 }: { backward?: boolean; limit?: number } = {}): Promise<void> {
  for (let i = 0; i < limit; i += 1) {
    if (await isFocused(target)) return;
    await page.keyboard.press(backward ? "Shift+Tab" : "Tab");
  }
  throw new Error(`${backward ? "Shift+Tab" : "Tab"} did not reach the control within ${String(limit)} presses.`);
}

/** Runs axe (with contrast) at 1280 and at 1024 px, checks there is no sideways scroll at either, and leaves the page at 1280 px. */
export async function expectAccessibleAtBothWidths(page: Page, what: string): Promise<void> {
  for (const width of [1280, 1024]) {
    await page.setViewportSize({ width, height: 900 });
    await expectNoAxeViolations(page, `${what} at ${String(width)} px`);
    expect(await scrollsSideways(page), `${what} scrolls sideways at ${String(width)} px`).toBe(false);
  }
  await page.setViewportSize({ width: 1280, height: 900 });
}

/** One message sent through the API from inside `page` (its own origin and sign-in cookie, the antiforgery token as the app sends it). */
interface SendResult {
  status: number;
  retryAfter: number | null;
}

async function sendFromPage(page: Page, url: string, body: string): Promise<SendResult> {
  return page.evaluate(
    async ({ url: target, body: text }) => {
      const token = (await (await fetch("/api/account/antiforgery", { credentials: "same-origin", headers: { Accept: "application/json" } })).json()) as {
        token: string;
      };
      const response = await fetch(target, {
        method: "POST",
        credentials: "same-origin",
        headers: { "Content-Type": "application/json", Accept: "application/json", "X-CSRF-TOKEN": token.token },
        body: JSON.stringify({ clientMessageId: crypto.randomUUID(), body: text }),
      });
      const retry = response.headers.get("Retry-After");
      return { status: response.status, retryAfter: retry === null ? null : Number(retry) };
    },
    { url, body },
  );
}

/**
 * Sends `count` made-up messages through the API from `page`, to `url` (the dealer's support thread or the staff endpoint). The chat
 * rate limit is 30 a minute per person: a refusal (429) is waited out once, for exactly the time the server's Retry-After says.
 */
export async function seedMessages(page: Page, url: string, count: number, label: string): Promise<void> {
  for (let i = 1; i <= count; i += 1) {
    const body = `E2E test seed message ${String(i)} from ${label}, not a real conversation`;
    let result = await sendFromPage(page, url, body);
    if (result.status === 429) {
      const wait = (result.retryAfter ?? 60) * 1000 + 250;
      // The server's own instruction (Retry-After), not a wait for the page.
      await new Promise((resolve) => {
        setTimeout(resolve, wait);
      });
      result = await sendFromPage(page, url, body);
    }
    // 201: stored as a new message.
    expect(result.status, `seed message ${String(i)} from ${label}`).toBe(201);
  }
}

/** The dealer's support thread id, read (or created) from inside the administrator's page. */
export async function supportThreadId(page: Page): Promise<string> {
  return page.evaluate(async () => {
    const response = await fetch("/api/chat/support", { credentials: "same-origin", headers: { Accept: "application/json" } });
    const thread = (await response.json()) as { id: string };
    return thread.id;
  });
}
