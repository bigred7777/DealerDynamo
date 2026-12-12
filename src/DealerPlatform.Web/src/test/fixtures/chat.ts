import { act } from "@testing-library/react";
import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { fakeRealtime } from "../fakeRealtime";
import { problemResponse, testAntiforgeryToken } from "../handlers";
import { fakeServerNow, fakeTenantId } from "./tenants";

export type ChatThreadView = components["schemas"]["ChatThreadView"];
export type ChatMessagePage = components["schemas"]["ChatMessagePage"];
export type ChatMessageView = components["schemas"]["ChatMessageView"];
export type ChatColleagueView = components["schemas"]["ChatColleagueView"];
export type ChatSummaryView = components["schemas"]["ChatSummaryView"];
export type OpsChatInbox = components["schemas"]["OpsChatInbox"];
export type OpsChatMessagePage = components["schemas"]["OpsChatMessagePage"];
export type OpsChatMessageView = components["schemas"]["OpsChatMessageView"];
export type ChatStatusValue = ChatColleagueView["status"];
export type FakeTenantStatus = components["schemas"]["OpsChatInboxRow"]["status"];

/** A made-up dealership user id. */
export function fakeUserId(n: number): string {
  return `00000000-0000-4000-a000-${n.toString(16).padStart(12, "0")}`;
}

/** A made-up thread id. */
export function fakeThreadId(n: number): string {
  return `00000000-0000-4000-b000-${n.toString(16).padStart(12, "0")}`;
}

/** A made-up client message id. */
export function fakeClientId(n: number): string {
  return `00000000-0000-4000-8000-c0000000${n.toString(16).padStart(4, "0")}`;
}

/** A dealership user the fake knows. */
export interface ChatUserFixture {
  userId: string;
  displayName: string;
  /** The user's dealership; default the fake's own (`tenantId`). */
  tenantId?: string;
  /** Active (default true). Not Active: disabled, or invited and never signed in. */
  active?: boolean;
  /** What colleagues see while Active (default Offline). */
  status?: ChatStatusValue;
}

/** A dealership the staff side knows. */
export interface ChatTenantFixture {
  tenantId: string;
  name: string;
  status?: FakeTenantStatus;
}

/** Who the requests come from: a dealership user of the fake's dealership, or a staff member (by sign-in subject). */
export type FakeChatCaller = { kind: "dealer"; userId: string; supportPermission?: boolean } | { kind: "staff"; subject: string };

/** Who writes a seeded or posted message: a dealership user, or a staff member by sign-in subject. */
export type ChatAuthor = { user: string } | { staff: string };

export interface SeedMessage {
  from: ChatAuthor;
  body: string;
  /** Default: the fake's clock, never before the thread's last message. */
  sentAt?: string;
}

export interface FakeChatOptions {
  caller: FakeChatCaller;
  /** The caller's dealership (a dealer caller's own). Default `fakeTenantId(1)`. */
  tenantId?: string;
  /** Every dealership user the fake knows, the caller included; each in `tenantId` unless it says otherwise. */
  users?: ChatUserFixture[];
  /** Dealerships for the staff side. Default one: `tenantId`, "Example Motors", Active. */
  tenants?: ChatTenantFixture[];
  /** Staff sign-in subject to sign-in address; a subject missing here is an account that no longer exists. */
  staffAddresses?: Record<string, string>;
  /** The server's clock. Default `fakeServerNow`. */
  now?: () => Date;
  /** The `Retry-After` a refused send carries, in seconds. Default 42. */
  retryAfterSeconds?: number;
  /**
   * The caller's own sends are nudged on the fake hub as the real server does: once stored, before the answer is released (default
   * true). False: silence, for tests about a lost nudge or about the answer arriving first.
   */
  nudgeOwnSends?: boolean;
}

/** One request the fake received: never a body or a header. */
export interface ChatRequest {
  method: string;
  path: string;
  query: string;
}

/** A nudge as the hubs would send it after a store. */
export type ChatNudge = { type: "message"; payload: { threadId: string; seq: number } } | { type: "support"; payload: { tenantId: string; seq: number } };

export interface HeldChatRequest {
  arrived: Promise<void>;
  release: () => void;
}

export interface FakeChatServer {
  handlers: HttpHandler[];
  requests: ChatRequest[];
  /** Creates (or finds) the direct thread between the caller and `otherUserId` (or between `between` when given), with messages. */
  seedDirect: (otherUserId: string, messages?: SeedMessage[], between?: [string, string]) => string;
  /** Creates (or finds) a dealership's support thread, with messages. */
  seedSupport: (tenantId?: string, messages?: SeedMessage[]) => string;
  /** Stores a message as someone else would (no rules checked): its sequence, and the nudge the caller's hub would get (if any). */
  postAs: (from: ChatAuthor, threadId: string, body: string) => { seq: number; nudge: ChatNudge | undefined };
  /** Every nudge the fake sent by itself for the caller's own sends, in order. */
  nudged: ChatNudge[];
  /** Sends a nudge on the fake hub, inside `act`. */
  deliver: (nudge: ChatNudge | undefined) => void;
  /** The thread's stored messages, oldest first. */
  messages: (threadId: string) => readonly StoredMessage[];
  /** A user's last-read sequence in a thread (default the dealer caller). */
  lastRead: (threadId: string, userId?: string) => number;
  setActive: (userId: string, active: boolean) => void;
  setPresence: (userId: string, status: ChatStatusValue) => void;
  setTenantStatus: (tenantId: string, status: FakeTenantStatus) => void;
  setSupportPermission: (allowed: boolean) => void;
  /** The caller's next new send is refused 429 until `resetRateLimit()`. */
  exhaustRateLimit: () => void;
  resetRateLimit: () => void;
  /** The states the caller's status heartbeats said, in order ("cleared" for a DELETE). */
  presenceCalls: string[];
  /** Holds the next request to `method path` (the path without query) until released, before it is handled. */
  hold: (method: string, path: string) => HeldChatRequest;
  /** Handles the next request to `method path` (a send is stored), then holds its answer until released. */
  holdAnswer: (method: string, path: string) => HeldChatRequest;
  /** The next request to `method path` fails: no response at all ("network"), or this status with a plain problem. */
  failNext: (method: string, path: string, failure: "network" | number) => void;
}

export interface StoredMessage {
  seq: number;
  senderKind: "User" | "Staff";
  senderUserId: string | null;
  staffSubject: string | null;
  body: string;
  sentAt: string;
  clientMessageId: string;
}

interface ThreadState {
  id: string;
  tenantId: string;
  kind: "Support" | "Direct";
  members: string[];
  messages: StoredMessage[];
  lastRead: Map<string, number>;
  waitingSince: string | null;
}

const guid = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
const emptyGuid = "00000000-0000-0000-0000-000000000000";
const supportName = "DealerDynamo support";
const removedStaff = "DealerDynamo staff";
const maxBody = 4000;
const sendLimit = 30;
const presenceLimit = 30;

/** `ChatService.HasVisibleText`: a character that is not white space, a control character or a format character. */
/** Registers a hold for the next `method path`. */
function holdIn(holds: Map<string, { arrive: () => void; released: Promise<void> }>, method: string, path: string): HeldChatRequest {
  let arrive: () => void = () => undefined;
  let release: () => void = () => undefined;
  const arrived = new Promise<void>((resolve) => {
    arrive = resolve;
  });
  const released = new Promise<void>((resolve) => {
    release = resolve;
  });
  holds.set(`${method.toUpperCase()} ${path}`, { arrive, released });
  return { arrived, release };
}

const hasVisibleText = (text: string) => /[^\s\p{Cc}\p{Cf}]/u.test(text);

const notFound = (title: string) => problemResponse(404, "not-found", title);
const invalid = (errors: Record<string, string>) => problemResponse(400, "validation-failed", "The request is not valid.", { detail: "One or more fields are invalid.", errors });

/** What a field binds as: a GUID, a string or a 64-bit integer, each nullable (`Guid?`, `string?`, `long?`). */
type FieldKind = "guid" | "string" | "long";

/** ASP.NET's answer to a body that does not bind: a bare 400 problem, before the endpoint runs (so before any 404). */
const badRequest = () =>
  new HttpResponse(JSON.stringify({ type: "https://tools.ietf.org/html/rfc9110#section-15.5.1", title: "Bad Request", status: 400 }), {
    status: 400,
    headers: { "Content-Type": "application/problem+json" },
  });

/**
 * Binds a JSON body to a record as minimal APIs do (System.Text.Json web defaults): the body must be a JSON object; property names
 * match case-insensitively; a missing property or null is null; a number may also come as a numeric string; anything else that does not
 * fit (a GUID that does not parse, a fraction, a string for a GUID that is not one) fails binding.
 */
async function bindBody(request: Request, fields: Record<string, FieldKind>): Promise<Record<string, unknown> | Response> {
  let body: unknown;
  try {
    body = await request.json();
  } catch {
    return badRequest();
  }
  if (typeof body !== "object" || body === null || Array.isArray(body)) return badRequest();
  const given = new Map(Object.entries(body).map(([name, value]) => [name.toLowerCase(), value as unknown]));
  const bound: Record<string, unknown> = {};
  for (const [name, kind] of Object.entries(fields)) {
    const value = given.get(name.toLowerCase());
    if (value === undefined || value === null) {
      bound[name] = null;
      continue;
    }
    if (kind === "string") {
      if (typeof value !== "string") return badRequest();
      bound[name] = value;
    } else if (kind === "guid") {
      if (typeof value !== "string" || !guid.test(value)) return badRequest();
      bound[name] = value;
    } else {
      const number = typeof value === "string" && /^-?\d+$/.test(value.trim()) ? Number(value.trim()) : value;
      if (typeof number !== "number" || !Number.isSafeInteger(number)) return badRequest();
      bound[name] = number;
    }
  }
  return bound;
}

/** A query integer as ASP.NET binds it: absent, a number, or a binding failure (400). */
function queryInt(params: URLSearchParams, name: string): number | undefined | "bad" {
  const raw = params.get(name);
  if (raw === null || raw === "") return undefined;
  return /^-?\d+$/.test(raw) ? Number(raw) : "bad";
}

/**
 * A fake of the chat endpoints (`/api/chat` for a dealership user, `/ops/chat` and `/ops/tenants/{id}/chat` for staff) that answers as
 * the real server does (Tasks 2 to 4), in the same order of checks:
 * - dealership send: thread readable (else 404) -> validation 400 (`clientMessageId`, `body`) -> replay of a stored client id 200
 *   (not counted, even once the colleague is disabled) -> direct thread whose other member is not Active 409 `chat-user-disabled` ->
 *   30 new sends a minute 429 with `Retry-After` -> 201;
 * - staff send: unknown dealer 404 -> validation 400 -> Closed 409 `tenant-closed` (before the replay check) -> replay 200 -> 429 -> 201;
 * - lists: access 404 -> `take` 1..100, `before` with `after` (on `before`), `before` < 1, `after` < 0 -> 400; pages ascend by sequence,
 *   `hasEarlier` when the lowest item is above 1, false on an empty page;
 * - a thread the caller may not read is 404 like an unknown one; only `GET /api/chat/support` answers 403 without `chat.support`;
 * - dealers see staff as exactly "DealerDynamo support", null `senderUserId`, `mine` false; staff see the address, or
 *   "DealerDynamo staff" for a removed account, `mine` for their own;
 * - read markers never move backwards; null means the newest; sending moves the sender's own.
 * - a JSON body binds as minimal APIs bind it (case-insensitive names, null or absent is null, numbers also from numeric strings); one
 *   that does not bind is a bare 400 before the endpoint runs, so before any 404.
 * The caller's own sends are nudged as the real server nudges them, once stored and before the answer (`nudgeOwnSends: false` for
 * silence); messages others write (`postAs`) are nudged only when a test calls `deliver`.
 */
export function fakeChatServer(options: FakeChatOptions): FakeChatServer {
  const ownTenant = (options.tenantId ?? fakeTenantId(1)).toLowerCase();
  const now = options.now ?? (() => fakeServerNow);
  const retryAfter = options.retryAfterSeconds ?? 42;
  const caller = options.caller;
  const staffAddresses = options.staffAddresses ?? {};
  const users = new Map<string, Required<ChatUserFixture>>();
  for (const user of options.users ?? []) {
    users.set(user.userId.toLowerCase(), {
      userId: user.userId.toLowerCase(),
      displayName: user.displayName,
      tenantId: (user.tenantId ?? ownTenant).toLowerCase(),
      active: user.active ?? true,
      status: user.status ?? "Offline",
    });
  }
  const tenants = new Map<string, Required<ChatTenantFixture>>();
  for (const tenant of options.tenants ?? [{ tenantId: ownTenant, name: "Example Motors" }]) {
    tenants.set(tenant.tenantId.toLowerCase(), { tenantId: tenant.tenantId.toLowerCase(), name: tenant.name, status: tenant.status ?? "Active" });
  }
  let supportPermission = caller.kind === "dealer" ? (caller.supportPermission ?? true) : false;
  const me = caller.kind === "dealer" ? caller.userId.toLowerCase() : undefined;
  const threads = new Map<string, ThreadState>();
  const requests: ChatRequest[] = [];
  const presenceCalls: string[] = [];
  const nudged: ChatNudge[] = [];
  const nudgeOwnSends = options.nudgeOwnSends ?? true;
  /** After a store by the caller: the nudge the real server sends to the caller's own connections, before answering. */
  const nudgeOwn = (thread: ThreadState, seq: number) => {
    const nudge = nudgeFor(thread, seq);
    if (!nudgeOwnSends || nudge === undefined) return;
    nudged.push(nudge);
    fakeRealtime().emit(nudge.type, nudge.payload);
  };
  let sends = 0;
  let presenceHits = 0;
  let threadCount = 0;
  let generatedClientIds = 0;
  const holds = new Map<string, { arrive: () => void; released: Promise<void> }>();
  const answerHolds = new Map<string, { arrive: () => void; released: Promise<void> }>();
  const failures = new Map<string, "network" | number>();

  const newThreadId = () => {
    threadCount += 1;
    return fakeThreadId(0xf000 + threadCount);
  };

  const directKey = (a: string, b: string) => [a, b].sort().join("|");
  const findDirect = (a: string, b: string) => [...threads.values()].find((t) => t.kind === "Direct" && directKey(t.members[0] ?? "", t.members[1] ?? "") === directKey(a, b));
  const findSupport = (tenantId: string) => [...threads.values()].find((t) => t.kind === "Support" && t.tenantId === tenantId);
  const lastSeq = (thread: ThreadState) => thread.messages.at(-1)?.seq ?? 0;
  const lastAt = (thread: ThreadState) => thread.messages.at(-1)?.sentAt ?? null;
  const readOf = (thread: ThreadState, userId: string) => thread.lastRead.get(userId) ?? 0;

  function openDirect(a: string, b: string): ThreadState {
    const existing = findDirect(a, b);
    if (existing !== undefined) return existing;
    const thread: ThreadState = { id: newThreadId(), tenantId: users.get(a)?.tenantId ?? ownTenant, kind: "Direct", members: [a, b], messages: [], lastRead: new Map([[a, 0], [b, 0]]), waitingSince: null };
    threads.set(thread.id, thread);
    return thread;
  }

  function openSupport(tenantId: string): ThreadState {
    const existing = findSupport(tenantId);
    if (existing !== undefined) return existing;
    const thread: ThreadState = { id: newThreadId(), tenantId, kind: "Support", members: [], messages: [], lastRead: new Map(), waitingSince: null };
    threads.set(thread.id, thread);
    return thread;
  }

  /** Stores a message (the caller has checked everything): sequence, time never before the last, own marker, inbox. */
  function store(thread: ThreadState, from: ChatAuthor, body: string, clientMessageId: string, sentAt?: string): StoredMessage {
    const clock = now().toISOString();
    const last = lastAt(thread);
    const at = sentAt ?? (last !== null && last > clock ? last : clock);
    const message: StoredMessage = {
      seq: lastSeq(thread) + 1,
      senderKind: "user" in from ? "User" : "Staff",
      senderUserId: "user" in from ? from.user.toLowerCase() : null,
      staffSubject: "staff" in from ? from.staff : null,
      body: body.trim(),
      sentAt: at,
      clientMessageId,
    };
    thread.messages.push(message);
    if (message.senderUserId !== null && readOf(thread, message.senderUserId) < message.seq) thread.lastRead.set(message.senderUserId, message.seq);
    if (thread.kind === "Support") thread.waitingSince = message.senderKind === "User" ? (thread.waitingSince ?? at) : null;
    return message;
  }

  const nextClientId = () => {
    generatedClientIds += 1;
    return fakeClientId(0x8000 + generatedClientIds);
  };

  function nudgeFor(thread: ThreadState, seq: number): ChatNudge | undefined {
    if (caller.kind === "staff") return thread.kind === "Support" ? { type: "support", payload: { tenantId: thread.tenantId, seq } } : undefined;
    if (thread.tenantId !== ownTenant) return undefined;
    if (thread.kind === "Support") return supportPermission ? { type: "message", payload: { threadId: thread.id, seq } } : undefined;
    return me !== undefined && thread.members.includes(me) ? { type: "message", payload: { threadId: thread.id, seq } } : undefined;
  }

  // ---------------------------------------------------------------- views

  const dealerView = (m: StoredMessage): ChatMessageView =>
    m.senderKind === "User"
      ? { seq: m.seq, sender: users.get(m.senderUserId ?? "")?.displayName ?? "", senderUserId: m.senderUserId, mine: m.senderUserId === me, body: m.body, sentAt: m.sentAt }
      : { seq: m.seq, sender: supportName, senderUserId: null, mine: false, body: m.body, sentAt: m.sentAt };

  const staffView = (m: StoredMessage): OpsChatMessageView =>
    m.senderKind === "Staff"
      ? {
          seq: m.seq,
          senderKind: "Staff",
          sender: staffAddresses[m.staffSubject ?? ""] ?? removedStaff,
          mine: caller.kind === "staff" && m.staffSubject === caller.subject,
          body: m.body,
          sentAt: m.sentAt,
        }
      : { seq: m.seq, senderKind: "User", sender: users.get(m.senderUserId ?? "")?.displayName ?? "", mine: false, body: m.body, sentAt: m.sentAt };

  /** `ChatService.ListAsync`: newest `take`, or below `before`, or above `after`; ascending. */
  function page(thread: ThreadState | undefined, before: number | undefined, after: number | undefined, take: number) {
    const all = thread?.messages ?? [];
    const items =
      after !== undefined
        ? all.filter((m) => m.seq > after).slice(0, take)
        : (before !== undefined ? all.filter((m) => m.seq < before) : all).slice(-take);
    const highest = thread === undefined ? 0 : lastSeq(thread);
    return { items, hasEarlier: items.length > 0 && (items[0]?.seq ?? 0) > 1, lastSeq: Math.max(highest, items.at(-1)?.seq ?? 0) };
  }

  /** The list parameters, or the 400 the server gives. */
  function listParams(url: URL): { before: number | undefined; after: number | undefined; take: number } | Response {
    const before = queryInt(url.searchParams, "before");
    const after = queryInt(url.searchParams, "after");
    const take = queryInt(url.searchParams, "take");
    if (before === "bad" || after === "bad" || take === "bad") return invalid({ query: "Not a number." });
    const errors: Record<string, string> = {};
    const size = take ?? 50;
    if (size < 1 || size > 100) errors["take"] = "Must be between 1 and 100.";
    if (before !== undefined && after !== undefined) errors["before"] = "Use before or after, not both.";
    else if (before !== undefined && before < 1) errors["before"] = "Must be a sequence of 1 or more.";
    else if (after !== undefined && after < 0) errors["after"] = "Must be a sequence of 0 or more.";
    if (Object.keys(errors).length > 0) return invalid(errors);
    return { before, after, take: size };
  }

  /** The send body's two fields after binding, or the 400 the server gives (field errors on `clientMessageId` and `body`). */
  function sendFields(bound: Record<string, unknown>): { clientMessageId: string; text: string } | Response {
    const errors: Record<string, string> = {};
    const id = bound["clientMessageId"];
    if (typeof id !== "string" || id === emptyGuid) errors["clientMessageId"] = "Required: a new id for each message, the same id when sending it again.";
    const text = typeof bound["body"] === "string" ? bound["body"].trim() : "";
    if (!hasVisibleText(text)) errors["body"] = "Required.";
    else if (text.length > maxBody) errors["body"] = "At most 4,000 characters.";
    if (Object.keys(errors).length > 0) return invalid(errors);
    return { clientMessageId: (id as string).toLowerCase(), text };
  }

  const rateLimited = () =>
    problemResponse(429, "rate-limited", "Too many messages. Try again in a moment.", {}, { "Retry-After": String(retryAfter) });

  /** The thread a dealership caller may read: a direct thread they are in, the support thread with the permission. */
  function readable(threadId: string): ThreadState | undefined {
    const thread = threads.get(threadId.toLowerCase());
    if (thread === undefined || thread.tenantId !== ownTenant || me === undefined) return undefined;
    if (thread.kind === "Support") return supportPermission ? thread : undefined;
    return thread.members.includes(me) ? thread : undefined;
  }

  // ---------------------------------------------------------------- the request pipeline

  type Handle = (request: Request, url: URL, params: Record<string, string>) => Promise<Response> | Response;

  /** Records the request, then: a held request waits, a planned failure answers, the wrong audience is refused, writes need the token. */
  const route = (audience: "dealer" | "staff", handle: Handle) => async ({ request, params }: { request: Request; params: Record<string, string | readonly string[] | undefined> }) => {
    const url = new URL(request.url);
    requests.push({ method: request.method, path: url.pathname, query: url.search });
    const key = `${request.method} ${url.pathname}`;
    const hold = holds.get(key);
    if (hold !== undefined) {
      holds.delete(key);
      hold.arrive();
      await hold.released;
    }
    const failure = failures.get(key);
    if (failure !== undefined) {
      failures.delete(key);
      if (failure === "network") return HttpResponse.error();
      return problemResponse(failure, failure >= 500 ? "server-error" : "conflict", "The request failed.");
    }
    if (caller.kind !== audience) return problemResponse(403, "forbidden", "Not allowed for this account.");
    if (request.method !== "GET" && request.headers.get("X-CSRF-TOKEN") !== testAntiforgeryToken) {
      return problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.");
    }
    const flat: Record<string, string> = {};
    for (const [name, value] of Object.entries(params)) if (typeof value === "string") flat[name] = value;
    // The routes' {id:guid} constraint: anything else matches no endpoint.
    for (const value of Object.values(flat)) if (!guid.test(value)) return notFound("Not found.");
    const answer = await handle(request, url, flat);
    const answerHold = answerHolds.get(key);
    if (answerHold !== undefined) {
      answerHolds.delete(key);
      answerHold.arrive();
      await answerHold.released;
    }
    return answer;
  };

  const handlers: HttpHandler[] = [
    http.get(
      "/api/chat/summary",
      route("dealer", () => {
        const mine = [...threads.values()].filter((t) => t.tenantId === ownTenant && t.kind === "Direct" && me !== undefined && t.members.includes(me));
        const colleaguesUnread = mine.reduce((sum, t) => sum + Math.max(0, lastSeq(t) - readOf(t, me ?? "")), 0);
        const support = findSupport(ownTenant);
        const supportUnread = supportPermission ? (support === undefined ? 0 : Math.max(0, lastSeq(support) - readOf(support, me ?? ""))) : null;
        return HttpResponse.json({ colleaguesUnread, supportUnread } satisfies ChatSummaryView);
      }),
    ),
    http.get(
      "/api/chat/colleagues",
      route("dealer", () => {
        const rows = [...users.values()]
          .filter((u) => u.tenantId === ownTenant && u.userId !== me)
          .map((u) => ({ user: u, thread: me === undefined ? undefined : findDirect(me, u.userId) }))
          .filter(({ user, thread }) => user.active || thread !== undefined)
          .sort((a, b) => a.user.displayName.localeCompare(b.user.displayName, "en") || a.user.userId.localeCompare(b.user.userId))
          .map(
            ({ user, thread }): ChatColleagueView => ({
              userId: user.userId,
              displayName: user.displayName,
              active: user.active,
              status: user.active ? user.status : "Offline",
              threadId: thread?.id ?? null,
              unread: thread === undefined ? 0 : Math.max(0, lastSeq(thread) - readOf(thread, me ?? "")),
              lastMessageAt: thread === undefined ? null : lastAt(thread),
            }),
          );
        return HttpResponse.json(rows);
      }),
    ),
    http.put(
      "/api/chat/direct/:userId",
      route("dealer", (_request, _url, params) => {
        const userId = (params["userId"] ?? "").toLowerCase();
        const user = users.get(userId);
        if (userId === me || user === undefined || user.tenantId !== ownTenant) return notFound("The user was not found.");
        if (!user.active) return problemResponse(409, "conflict", "This colleague can no longer receive messages.", { reasonCode: "chat-user-disabled" });
        const thread = openDirect(me ?? "", userId);
        return HttpResponse.json({ id: thread.id, kind: "Direct", lastSeq: lastSeq(thread), lastReadSeq: readOf(thread, me ?? "") } satisfies ChatThreadView);
      }),
    ),
    http.get(
      "/api/chat/support",
      route("dealer", () => {
        if (!supportPermission) return problemResponse(403, "forbidden", "You do not have access to this.");
        const thread = openSupport(ownTenant);
        if (!thread.lastRead.has(me ?? "")) thread.lastRead.set(me ?? "", 0);
        return HttpResponse.json({ id: thread.id, kind: "Support", lastSeq: lastSeq(thread), lastReadSeq: readOf(thread, me ?? "") } satisfies ChatThreadView);
      }),
    ),
    http.get(
      "/api/chat/threads/:threadId/messages",
      route("dealer", (_request, url, params) => {
        const thread = readable(params["threadId"] ?? "");
        if (thread === undefined) return notFound("The conversation was not found.");
        const query = listParams(url);
        if (query instanceof Response) return query;
        const result = page(thread, query.before, query.after, query.take);
        return HttpResponse.json({ items: result.items.map(dealerView), hasEarlier: result.hasEarlier, lastSeq: result.lastSeq, lastReadSeq: readOf(thread, me ?? "") } satisfies ChatMessagePage);
      }),
    ),
    http.post(
      "/api/chat/threads/:threadId/messages",
      route("dealer", async (request, _url, params) => {
        const bound = await bindBody(request, { clientMessageId: "guid", body: "string" });
        if (bound instanceof Response) return bound;
        const thread = readable(params["threadId"] ?? "");
        if (thread === undefined) return notFound("The conversation was not found.");
        const body = sendFields(bound);
        if (body instanceof Response) return body;
        const stored = thread.messages.find((m) => m.senderUserId === me && m.clientMessageId === body.clientMessageId);
        if (stored !== undefined) return HttpResponse.json(dealerView(stored), { status: 200 });
        if (thread.kind === "Direct" && !thread.members.some((m) => m !== me && users.get(m)?.active === true)) {
          return problemResponse(409, "conflict", "This colleague can no longer receive messages.", { reasonCode: "chat-user-disabled" });
        }
        sends += 1;
        if (sends > sendLimit) return rateLimited();
        const message = store(thread, { user: me ?? "" }, body.text, body.clientMessageId);
        nudgeOwn(thread, message.seq);
        return HttpResponse.json(dealerView(message), { status: 201, headers: { Location: `/api/chat/threads/${thread.id}/messages` } });
      }),
    ),
    http.put(
      "/api/chat/threads/:threadId/read",
      route("dealer", async (request, _url, params) => {
        const bound = await bindBody(request, { seq: "long" });
        if (bound instanceof Response) return bound;
        const thread = readable(params["threadId"] ?? "");
        if (thread === undefined) return notFound("The conversation was not found.");
        const seq = bound["seq"] as number | null;
        if (seq !== null && seq < 0) return invalid({ seq: "Must be a sequence of 0 or more, or empty for the newest." });
        const target = Math.min(seq ?? lastSeq(thread), lastSeq(thread));
        if (target > readOf(thread, me ?? "")) thread.lastRead.set(me ?? "", target);
        else if (!thread.lastRead.has(me ?? "")) thread.lastRead.set(me ?? "", 0);
        return new HttpResponse(null, { status: 204 });
      }),
    ),
    http.put(
      "/api/chat/presence",
      route("dealer", async (request) => {
        const bound = await bindBody(request, { state: "string" });
        if (bound instanceof Response) return bound;
        const state = typeof bound["state"] === "string" ? bound["state"].trim().toLowerCase() : "";
        if (state !== "active" && state !== "away") return invalid({ state: "Must be active or away." });
        presenceHits += 1;
        if (presenceHits > presenceLimit) return problemResponse(429, "rate-limited", "Too many status updates. Try again in a moment.", {}, { "Retry-After": String(retryAfter) });
        presenceCalls.push(state);
        return new HttpResponse(null, { status: 204 });
      }),
    ),
    http.delete(
      "/api/chat/presence",
      route("dealer", () => {
        presenceCalls.push("cleared");
        return new HttpResponse(null, { status: 204 });
      }),
    ),
    http.get(
      "/ops/chat/inbox",
      route("staff", () => {
        const rows = [...threads.values()]
          .filter((t) => t.kind === "Support" && t.messages.length > 0 && tenants.has(t.tenantId))
          .map((t) => {
            const tenant = tenants.get(t.tenantId);
            return {
              tenantId: t.tenantId,
              name: tenant?.name ?? "",
              status: tenant?.status ?? "Active",
              lastMessageAt: lastAt(t) ?? "",
              waitingSince: tenant?.status === "Closed" ? null : t.waitingSince,
            };
          })
          .sort((a, b) => {
            if ((a.waitingSince === null) !== (b.waitingSince === null)) return a.waitingSince === null ? 1 : -1;
            if (a.waitingSince !== null && b.waitingSince !== null && a.waitingSince !== b.waitingSince) return a.waitingSince < b.waitingSince ? -1 : 1;
            if (a.lastMessageAt !== b.lastMessageAt) return a.lastMessageAt > b.lastMessageAt ? -1 : 1;
            return a.tenantId.localeCompare(b.tenantId);
          });
        return HttpResponse.json({ waiting: rows.filter((r) => r.waitingSince !== null).length, items: rows } satisfies OpsChatInbox);
      }),
    ),
    http.get(
      "/ops/tenants/:tenantId/chat/messages",
      route("staff", (_request, url, params) => {
        const tenant = tenants.get((params["tenantId"] ?? "").toLowerCase());
        if (tenant === undefined) return notFound("The tenant or record was not found.");
        const query = listParams(url);
        if (query instanceof Response) return query;
        const closed = tenant.status === "Closed";
        const thread = findSupport(tenant.tenantId);
        const result = page(thread, query.before, query.after, query.take);
        return HttpResponse.json({ items: result.items.map(staffView), hasEarlier: result.hasEarlier, lastSeq: result.lastSeq, closed } satisfies OpsChatMessagePage);
      }),
    ),
    http.post(
      "/ops/tenants/:tenantId/chat/messages",
      route("staff", async (request, _url, params) => {
        const bound = await bindBody(request, { clientMessageId: "guid", body: "string" });
        if (bound instanceof Response) return bound;
        const tenant = tenants.get((params["tenantId"] ?? "").toLowerCase());
        if (tenant === undefined) return notFound("The tenant or record was not found.");
        const body = sendFields(bound);
        if (body instanceof Response) return body;
        if (tenant.status === "Closed") return problemResponse(409, "tenant-closed", "The tenant is closed.", { detail: "A closed dealership can only be viewed, never changed." });
        const subject = caller.kind === "staff" ? caller.subject : "";
        const existing = findSupport(tenant.tenantId);
        const stored = existing?.messages.find((m) => m.staffSubject === subject && m.clientMessageId === body.clientMessageId);
        if (stored !== undefined) return HttpResponse.json(staffView(stored), { status: 200 });
        sends += 1;
        if (sends > sendLimit) return rateLimited();
        const thread = existing ?? openSupport(tenant.tenantId);
        const message = store(thread, { staff: subject }, body.text, body.clientMessageId);
        nudgeOwn(thread, message.seq);
        return HttpResponse.json(staffView(message), { status: 201, headers: { Location: `/ops/tenants/${tenant.tenantId}/chat/messages` } });
      }),
    ),
  ];

  const seedInto = (thread: ThreadState, messages: SeedMessage[]) => {
    for (const m of messages) store(thread, m.from, m.body, nextClientId(), m.sentAt);
  };

  return {
    handlers,
    requests,
    presenceCalls,
    nudged,
    seedDirect: (otherUserId, messages = [], between) => {
      const [a, b] = between ?? [me ?? "", otherUserId];
      const thread = openDirect(a.toLowerCase(), b.toLowerCase());
      seedInto(thread, messages);
      return thread.id;
    },
    seedSupport: (tenantId = ownTenant, messages = []) => {
      const thread = openSupport(tenantId.toLowerCase());
      seedInto(thread, messages);
      return thread.id;
    },
    postAs: (from, threadId, body) => {
      const thread = threads.get(threadId.toLowerCase());
      if (thread === undefined) throw new Error("postAs: the fake has no such thread.");
      const message = store(thread, from, body, nextClientId());
      return { seq: message.seq, nudge: nudgeFor(thread, message.seq) };
    },
    deliver: (nudge) => {
      if (nudge === undefined) return;
      act(() => {
        fakeRealtime().emit(nudge.type, nudge.payload);
      });
    },
    messages: (threadId) => threads.get(threadId.toLowerCase())?.messages ?? [],
    lastRead: (threadId, userId) => {
      const thread = threads.get(threadId.toLowerCase());
      return thread === undefined ? 0 : readOf(thread, (userId ?? me ?? "").toLowerCase());
    },
    setActive: (userId, active) => {
      const user = users.get(userId.toLowerCase());
      if (user !== undefined) user.active = active;
    },
    setPresence: (userId, status) => {
      const user = users.get(userId.toLowerCase());
      if (user !== undefined) user.status = status;
    },
    setTenantStatus: (tenantId, status) => {
      const tenant = tenants.get(tenantId.toLowerCase());
      if (tenant !== undefined) tenant.status = status;
    },
    setSupportPermission: (allowed) => {
      supportPermission = allowed;
    },
    exhaustRateLimit: () => {
      sends = Math.max(sends, sendLimit);
    },
    resetRateLimit: () => {
      sends = 0;
    },
    hold: (method, path) => holdIn(holds, method, path),
    holdAnswer: (method, path) => holdIn(answerHolds, method, path),
    failNext: (method, path, failure) => {
      failures.set(`${method.toUpperCase()} ${path}`, failure);
    },
  };
}
