import { describe, expect, it } from "vitest";
import { testAntiforgeryToken, testProblemType } from "../handlers";
import { server } from "../server";
import { fakeChatServer, fakeClientId, fakeThreadId, fakeUserId, type FakeChatOptions } from "./chat";
import { fakeTenantId } from "./tenants";

// Fixture-level tests of the fake chat server: each refusal and rule it models, in the real server's order (ChatEndpoints.cs,
// OpsChatEndpoints.cs, ChatService.cs). Requests are made with fetch directly, so refusals the app's client never sends are reached too.

const me = fakeUserId(1);
const dana = fakeUserId(2);
const lee = fakeUserId(3);
const outsider = fakeUserId(9);
const tenant = fakeTenantId(1);
const otherTenant = fakeTenantId(2);
const staff = "11111111-1111-4111-8111-111111111111";
const otherStaff = "22222222-2222-4222-8222-222222222222";
const goneStaff = "33333333-3333-4333-8333-333333333333";

interface Answer {
  status: number;
  type: string | undefined;
  reasonCode: string | undefined;
  errors: Record<string, unknown> | undefined;
  body: Record<string, unknown>;
  retryAfter: string | null;
}

async function call(method: string, path: string, body?: unknown, csrf = true): Promise<Answer> {
  const headers = new Headers();
  if (method !== "GET" && csrf) headers.set("X-CSRF-TOKEN", testAntiforgeryToken);
  const init: RequestInit = { method, headers };
  if (body !== undefined) {
    headers.set("Content-Type", "application/json");
    init.body = JSON.stringify(body);
  }
  const response = await fetch(new URL(path, globalThis.location.origin), init);
  const text = await response.text();
  const parsed = (text === "" ? {} : JSON.parse(text)) as Record<string, unknown>;
  return {
    status: response.status,
    type: typeof parsed["type"] === "string" ? parsed["type"] : undefined,
    reasonCode: typeof parsed["reasonCode"] === "string" ? parsed["reasonCode"] : undefined,
    errors: typeof parsed["errors"] === "object" ? (parsed["errors"] as Record<string, unknown>) : undefined,
    body: parsed,
    retryAfter: response.headers.get("Retry-After"),
  };
}

function dealerFake(options: Partial<FakeChatOptions> = {}) {
  const fake = fakeChatServer({
    caller: { kind: "dealer", userId: me },
    users: [
      { userId: me, displayName: "Morgan Example" },
      { userId: dana, displayName: "Dana Example", status: "Online" },
      { userId: lee, displayName: "Lee Example" },
      { userId: outsider, displayName: "Other Dealer User", tenantId: otherTenant },
    ],
    staffAddresses: { [staff]: "agent@example.com" },
    ...options,
  });
  server.use(...fake.handlers);
  return fake;
}

function staffFake(options: Partial<FakeChatOptions> = {}) {
  const fake = fakeChatServer({
    caller: { kind: "staff", subject: staff },
    users: [{ userId: dana, displayName: "Dana Example" }],
    tenants: [
      { tenantId: tenant, name: "Example Motors" },
      { tenantId: otherTenant, name: "Sample Autos", status: "Closed" },
    ],
    staffAddresses: { [staff]: "agent@example.com", [otherStaff]: "colleague@example.com" },
    ...options,
  });
  server.use(...fake.handlers);
  return fake;
}

const send = (threadId: string, n: number, body: string = "Hello") => call("POST", `/api/chat/threads/${threadId}/messages`, { clientMessageId: fakeClientId(n), body });
const notFoundType = testProblemType("not-found");

describe("fake chat server: dealership side", () => {
  it("Unknown_and_other_dealerships_threads_are_not_found", async () => {
    const fake = dealerFake();
    const foreign = fake.seedDirect(outsider, [{ from: { user: outsider }, body: "Hi" }], [outsider, fakeUserId(10)]);
    for (const id of [fakeThreadId(77), foreign]) {
      expect((await call("GET", `/api/chat/threads/${id}/messages`)).type).toBe(notFoundType);
      expect((await send(id, 1)).status).toBe(404);
      expect((await call("PUT", `/api/chat/threads/${id}/read`, { seq: null })).status).toBe(404);
    }
  });

  it("A_direct_thread_is_closed_to_a_third_colleague", async () => {
    const fake = dealerFake();
    const theirs = fake.seedDirect(dana, [{ from: { user: dana }, body: "Private" }], [dana, lee]);
    expect((await call("GET", `/api/chat/threads/${theirs}/messages`)).status).toBe(404);
    expect((await send(theirs, 1)).status).toBe(404);
  });

  it("Support_needs_the_permission: 403 to open, 404 to read", async () => {
    const fake = dealerFake({ caller: { kind: "dealer", userId: me, supportPermission: false } });
    const support = fake.seedSupport();
    expect((await call("GET", "/api/chat/support")).status).toBe(403);
    expect((await call("GET", `/api/chat/threads/${support}/messages`)).status).toBe(404);
    expect((await call("GET", "/api/chat/summary")).body).toEqual({ colleaguesUnread: 0, supportUnread: null });
  });

  it("Opening_a_direct_thread: self, unknown and another dealership are not found; inactive is 409", async () => {
    const fake = dealerFake();
    for (const id of [me, fakeUserId(55), outsider]) expect((await call("PUT", `/api/chat/direct/${id}`)).status).toBe(404);
    fake.setActive(lee, false);
    const refused = await call("PUT", `/api/chat/direct/${lee}`);
    expect([refused.status, refused.reasonCode]).toEqual([409, "chat-user-disabled"]);
    const opened = await call("PUT", `/api/chat/direct/${dana}`);
    expect(opened.body).toMatchObject({ kind: "Direct", lastSeq: 0, lastReadSeq: 0 });
    expect((await call("PUT", `/api/chat/direct/${dana}`)).body["id"]).toBe(opened.body["id"]);
  });

  it("List_parameters_are_validated_after_access", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana);
    const base = `/api/chat/threads/${thread}/messages`;
    expect((await call("GET", `${base}?take=0`)).errors).toHaveProperty("take");
    expect((await call("GET", `${base}?take=101`)).errors).toHaveProperty("take");
    expect((await call("GET", `${base}?before=3&after=1`)).errors).toHaveProperty("before");
    expect((await call("GET", `${base}?before=0`)).errors).toHaveProperty("before");
    expect((await call("GET", `${base}?after=-1`)).errors).toHaveProperty("after");
    expect((await call("GET", `/api/chat/threads/${fakeThreadId(5)}/messages?take=0`)).status).toBe(404);
  });

  it("Pages_ascend_and_hasEarlier_follows_the_lowest_item", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana, Array.from({ length: 5 }, (_, i) => ({ from: { user: dana }, body: `m${String(i + 1)}` })));
    const base = `/api/chat/threads/${thread}/messages`;
    const newest = await call("GET", `${base}?take=2`);
    expect((newest.body["items"] as { seq: number }[]).map((m) => m.seq)).toEqual([4, 5]);
    expect(newest.body).toMatchObject({ hasEarlier: true, lastSeq: 5 });
    const earlier = await call("GET", `${base}?before=4&take=10`);
    expect((earlier.body["items"] as { seq: number }[]).map((m) => m.seq)).toEqual([1, 2, 3]);
    expect(earlier.body["hasEarlier"]).toBe(false);
    const after = await call("GET", `${base}?after=3&take=1`);
    expect((after.body["items"] as { seq: number }[]).map((m) => m.seq)).toEqual([4]);
    expect((await call("GET", `${base}?after=5`)).body).toMatchObject({ items: [], hasEarlier: false });
  });

  it("Staff_appear_to_dealers_as_DealerDynamo_support_only", async () => {
    const fake = dealerFake();
    const support = fake.seedSupport(undefined, [{ from: { staff }, body: "How can we help?" }]);
    const page = await call("GET", `/api/chat/threads/${support}/messages`);
    expect(page.body["items"]).toEqual([expect.objectContaining({ sender: "DealerDynamo support", senderUserId: null, mine: false })]);
    expect(JSON.stringify(page.body)).not.toContain("example.com");
  });

  it("Send_validation: client id and body, after access", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana);
    const base = `/api/chat/threads/${thread}/messages`;
    expect((await call("POST", base, { body: "Hi" })).errors).toHaveProperty("clientMessageId");
    expect((await call("POST", base, { clientMessageId: "00000000-0000-0000-0000-000000000000", body: "Hi" })).errors).toHaveProperty("clientMessageId");
    expect((await send(thread, 1, "  ​ \n")).errors).toEqual({ body: "Required." });
    expect((await send(thread, 1, "x".repeat(4001))).errors).toEqual({ body: "At most 4,000 characters." });
    const trimmed = await send(thread, 1, `  ${"x".repeat(4000)}  `);
    expect(trimmed.status).toBe(201);
    expect(fake.messages(thread)[0]?.body).toHaveLength(4000);
  });

  it("Writes_need_the_antiforgery_token", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana);
    expect((await call("POST", `/api/chat/threads/${thread}/messages`, { clientMessageId: fakeClientId(1), body: "Hi" }, false)).type).toBe(testProblemType("antiforgery-invalid"));
  });

  it("Replaying_a_client_message_id_returns_the_stored_message_even_once_the_colleague_is_disabled", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana);
    const first = await send(thread, 1, "Once");
    expect(first.status).toBe(201);
    fake.setActive(dana, false);
    const again = await send(thread, 1, "Changed text");
    expect(again.status).toBe(200);
    expect(again.body).toEqual(first.body);
    expect(fake.messages(thread)).toHaveLength(1);
    const refused = await send(thread, 2, "New");
    expect([refused.status, refused.reasonCode]).toEqual([409, "chat-user-disabled"]);
  });

  it("More_than_30_new_sends_a_minute_are_refused_with_Retry_After; replays are not counted", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana);
    for (let n = 1; n <= 30; n += 1) expect((await send(thread, n)).status).toBe(201);
    expect((await send(thread, 30)).status).toBe(200);
    const refused = await send(thread, 31);
    expect([refused.status, refused.type, refused.retryAfter]).toEqual([429, testProblemType("rate-limited"), "42"]);
    fake.resetRateLimit();
    expect((await send(thread, 31)).status).toBe(201);
  });

  it("Mark_read: null is the newest, never backwards, clamped, negative refused; sending moves the sender's own", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana, [1, 2, 3].map((n) => ({ from: { user: dana }, body: `m${String(n)}` })));
    const base = `/api/chat/threads/${thread}/read`;
    expect((await call("PUT", base, { seq: -1 })).errors).toHaveProperty("seq");
    expect((await call("PUT", base, { seq: 2 })).status).toBe(204);
    expect(fake.lastRead(thread)).toBe(2);
    await call("PUT", base, { seq: 1 });
    expect(fake.lastRead(thread)).toBe(2);
    await call("PUT", base, { seq: 99 });
    expect(fake.lastRead(thread)).toBe(3);
    fake.postAs({ user: dana }, thread, "m4");
    await call("PUT", base, { seq: null });
    expect(fake.lastRead(thread)).toBe(4);
    await send(thread, 1);
    expect(fake.lastRead(thread)).toBe(5);
  });

  it("A_body_that_does_not_bind_is_400_before_access_is_checked (as minimal APIs bind)", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana);
    const unknown = fakeThreadId(77);
    for (const id of [thread, unknown]) {
      const read = `/api/chat/threads/${id}/read`;
      for (const body of [{ seq: "abc" }, { seq: 1.5 }, { seq: true }, "not an object"]) {
        const answer = await call("PUT", read, body);
        expect([answer.status, answer.type], JSON.stringify(body)).toEqual([400, "https://tools.ietf.org/html/rfc9110#section-15.5.1"]);
      }
      expect((await call("POST", `/api/chat/threads/${id}/messages`, { clientMessageId: "not-a-guid", body: "Hi" })).status).toBe(400);
      expect((await call("POST", `/api/chat/threads/${id}/messages`, { clientMessageId: fakeClientId(1), body: 12 })).status).toBe(400);
    }
    expect((await call("PUT", "/api/chat/presence", { state: 3 })).status).toBe(400);
  });

  it("Mark_read_binds_null_absent_and_numeric_strings_as_the_server_does", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana, [1, 2, 3].map((n) => ({ from: { user: dana }, body: `m${String(n)}` })));
    const read = `/api/chat/threads/${thread}/read`;
    expect((await call("PUT", read, { Seq: "2" })).status).toBe(204);
    expect(fake.lastRead(thread)).toBe(2);
    expect((await call("PUT", read, {})).status).toBe(204);
    expect(fake.lastRead(thread)).toBe(3);
  });

  it("Own_sends_are_nudged_once_stored_and_before_the_answer, unless silenced", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana);
    const held = fake.holdAnswer("POST", `/api/chat/threads/${thread}/messages`);
    const answer = send(thread, 1);
    await held.arrived;
    expect(fake.nudged).toEqual([{ type: "message", payload: { threadId: thread, seq: 1 } }]);
    held.release();
    expect((await answer).status).toBe(201);
    expect((await send(thread, 1)).status).toBe(200);
    expect(fake.nudged).toHaveLength(1);

    const quiet = dealerFake({ nudgeOwnSends: false });
    const other = quiet.seedDirect(dana);
    await send(other, 2);
    expect(quiet.nudged).toEqual([]);
  });

  it("Colleagues: other Active users by name, inactive only with a conversation and Offline, unread and summary", async () => {
    const fake = dealerFake({
      users: [
        { userId: me, displayName: "Morgan Example" },
        { userId: dana, displayName: "Dana Example", status: "Online" },
        { userId: lee, displayName: "Lee Example", status: "Away" },
        { userId: fakeUserId(4), displayName: "Alex Gone", active: false, status: "Online" },
        { userId: fakeUserId(5), displayName: "Blair Gone", active: false },
        { userId: outsider, displayName: "Other Dealer User", tenantId: otherTenant },
      ],
    });
    const withAlex = fake.seedDirect(fakeUserId(4), [{ from: { user: fakeUserId(4) }, body: "Bye" }]);
    fake.seedDirect(dana, [1, 2].map((n) => ({ from: { user: dana }, body: `m${String(n)}` })));
    const list = (await call("GET", "/api/chat/colleagues")).body as unknown as { displayName: string; status: string; unread: number; threadId: string | null; active: boolean }[];
    expect(list.map((c) => [c.displayName, c.status, c.unread, c.active])).toEqual([
      ["Alex Gone", "Offline", 1, false],
      ["Dana Example", "Online", 2, true],
      ["Lee Example", "Away", 0, true],
    ]);
    expect(list[0]?.threadId).toBe(withAlex);
    expect((await call("GET", "/api/chat/summary")).body).toEqual({ colleaguesUnread: 3, supportUnread: 0 });
  });

  it("Status_heartbeats: active or away only", async () => {
    const fake = dealerFake();
    expect((await call("PUT", "/api/chat/presence", { state: "busy" })).errors).toHaveProperty("state");
    expect((await call("PUT", "/api/chat/presence", { state: " Away " })).status).toBe(204);
    expect((await call("DELETE", "/api/chat/presence")).status).toBe(204);
    expect(fake.presenceCalls).toEqual(["away", "cleared"]);
  });

  it("Staff_paths_are_refused_to_a_dealership_user", async () => {
    dealerFake();
    expect((await call("GET", "/ops/chat/inbox")).status).toBe(403);
  });

  it("postAs_returns_the_nudge_the_callers_hub_would_get", () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana);
    expect(fake.postAs({ user: dana }, thread, "Hi").nudge).toEqual({ type: "message", payload: { threadId: thread, seq: 1 } });
    const theirs = fake.seedDirect(dana, [], [dana, lee]);
    expect(fake.postAs({ user: dana }, theirs, "Hi").nudge).toBeUndefined();
  });
});

describe("fake chat server: staff side", () => {
  it("Unknown_dealer_is_not_found_for_reading_and_sending", async () => {
    staffFake();
    const unknown = fakeTenantId(99);
    expect((await call("GET", `/ops/tenants/${unknown}/chat/messages`)).type).toBe(notFoundType);
    expect((await call("POST", `/ops/tenants/${unknown}/chat/messages`, { body: "Hi" })).status).toBe(404);
  });

  it("No_conversation_yet_is_an_empty_page_with_the_closed_flag", async () => {
    staffFake();
    expect((await call("GET", `/ops/tenants/${tenant}/chat/messages`)).body).toEqual({ items: [], hasEarlier: false, lastSeq: 0, closed: false });
    expect((await call("GET", `/ops/tenants/${otherTenant}/chat/messages`)).body).toMatchObject({ closed: true });
  });

  it("Staff_see_addresses_You_is_theirs_and_a_removed_account_reads_DealerDynamo_staff", async () => {
    const fake = staffFake();
    fake.seedSupport(tenant, [
      { from: { user: dana }, body: "Hello" },
      { from: { staff }, body: "Mine" },
      { from: { staff: otherStaff }, body: "Colleague" },
      { from: { staff: goneStaff }, body: "Gone" },
    ]);
    const page = await call("GET", `/ops/tenants/${tenant}/chat/messages`);
    expect((page.body["items"] as { senderKind: string; sender: string; mine: boolean }[]).map((m) => [m.senderKind, m.sender, m.mine])).toEqual([
      ["User", "Dana Example", false],
      ["Staff", "agent@example.com", true],
      ["Staff", "colleague@example.com", false],
      ["Staff", "DealerDynamo staff", false],
    ]);
  });

  it("A_closed_dealer_refuses_a_send_after_validation_and_before_the_replay", async () => {
    const fake = staffFake();
    const path = `/ops/tenants/${tenant}/chat/messages`;
    expect((await call("POST", path, { clientMessageId: fakeClientId(1), body: "Reply" })).status).toBe(201);
    expect((await call("POST", path, { clientMessageId: fakeClientId(1), body: "Reply" })).status).toBe(200);
    fake.setTenantStatus(tenant, "Closed");
    expect((await call("POST", path, { body: "x" })).status).toBe(400);
    const replay = await call("POST", path, { clientMessageId: fakeClientId(1), body: "Reply" });
    expect([replay.status, replay.type]).toEqual([409, testProblemType("tenant-closed")]);
  });

  it("Staff_sends_are_rate_limited_too", async () => {
    const fake = staffFake();
    fake.exhaustRateLimit();
    const refused = await call("POST", `/ops/tenants/${tenant}/chat/messages`, { clientMessageId: fakeClientId(2), body: "Reply" });
    expect([refused.status, refused.retryAfter]).toEqual([429, "42"]);
  });

  it("Inbox: waiting first by longest wait, answered newest first, Closed never waiting", async () => {
    let clock = new Date("2026-12-10T12:00:00Z");
    const third = fakeTenantId(3);
    const fake = staffFake({
      now: () => clock,
      tenants: [
        { tenantId: tenant, name: "Example Motors" },
        { tenantId: otherTenant, name: "Sample Autos", status: "Closed" },
        { tenantId: third, name: "Third Cars" },
      ],
    });
    const a = fake.seedSupport(tenant);
    const b = fake.seedSupport(otherTenant);
    const c = fake.seedSupport(third);
    fake.postAs({ user: dana }, a, "First");
    clock = new Date("2026-12-10T12:05:00Z");
    fake.postAs({ user: dana }, a, "Still waiting");
    fake.postAs({ user: dana }, b, "Closed one");
    clock = new Date("2026-12-10T12:10:00Z");
    fake.postAs({ user: dana }, c, "Question");
    fake.postAs({ staff }, c, "Answer");
    const inbox = await call("GET", "/ops/chat/inbox");
    expect(inbox.body["waiting"]).toBe(1);
    expect((inbox.body["items"] as { name: string; waitingSince: string | null }[]).map((r) => [r.name, r.waitingSince])).toEqual([
      ["Example Motors", "2026-12-10T12:00:00.000Z"],
      ["Third Cars", null],
      ["Sample Autos", null],
    ]);
  });

  it("Dealership_paths_are_refused_to_staff", async () => {
    staffFake();
    expect((await call("GET", "/api/chat/summary")).status).toBe(403);
  });
});

describe("fake chat server: test controls", () => {
  it("failNext answers once with no response or a status", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana);
    fake.failNext("POST", `/api/chat/threads/${thread}/messages`, "network");
    await expect(send(thread, 1)).rejects.toThrow();
    fake.failNext("POST", `/api/chat/threads/${thread}/messages`, 503);
    expect((await send(thread, 1)).status).toBe(503);
    expect((await send(thread, 1)).status).toBe(201);
  });

  it("hold keeps a request until released", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana);
    const held = fake.hold("POST", `/api/chat/threads/${thread}/messages`);
    const answer = send(thread, 1);
    await held.arrived;
    expect(fake.messages(thread)).toHaveLength(0);
    held.release();
    expect((await answer).status).toBe(201);
  });

  it("records method, path and query, never a body", async () => {
    const fake = dealerFake();
    const thread = fake.seedDirect(dana);
    await send(thread, 1, "Private words");
    expect(JSON.stringify(fake.requests)).not.toContain("Private words");
    expect(fake.requests).toEqual([{ method: "POST", path: `/api/chat/threads/${thread}/messages`, query: "" }]);
  });
});
