import { describe, expect, it } from "vitest";
import { testAntiforgeryToken, testProblemType } from "../handlers";
import { server } from "../server";
import { adminConnection, adminOnboarding, fakeAdminServer, fakeSessionId, historyRow, liveSession, unknownDealerHandlers, type AdminHistory, type FakeAdminOptions } from "./admin";
import { settingRow } from "./settings";
import { fakeRooftopId, fakeServerNow } from "./tenants";

// Fixture-level tests of the fake dealer administration server: each refusal it models, in the real server's order (Task 2 report,
// Phase 1, section 6). Requests are made with fetch directly, so refusals the app's client would never let through are reached too.

const tenantId = "00000000-0000-4000-8000-00000000d001";
const otherTenant = "00000000-0000-4000-8000-00000000d002";
const store = fakeRooftopId(1);
const otherStore = fakeRooftopId(9);
const session = fakeSessionId(1);
const minutes = (n: number) => new Date(fakeServerNow.getTime() + n * 60_000).toISOString();

interface CallOptions {
  headers?: Record<string, string>;
  body?: unknown;
  /** Send the antiforgery token on a write (default true). */
  csrf?: boolean;
}

interface Answer {
  status: number;
  type: string | undefined;
  reasonCode: string | undefined;
  errors: Record<string, unknown> | undefined;
  title: string | undefined;
  body: unknown;
  etag: string | null;
}

async function call(method: string, path: string, { headers = {}, body, csrf = true }: CallOptions = {}): Promise<Answer> {
  const sent = new Headers(headers);
  if (method !== "GET" && csrf) sent.set("X-CSRF-TOKEN", testAntiforgeryToken);
  const init: RequestInit = { method, headers: sent };
  if (body !== undefined) {
    sent.set("Content-Type", "application/json");
    init.body = JSON.stringify(body);
  }
  const response = await fetch(new URL(path, globalThis.location.origin), init);
  const text = await response.text();
  const parsed: unknown = text === "" ? undefined : JSON.parse(text);
  const problem = typeof parsed === "object" && parsed !== null && !Array.isArray(parsed) ? (parsed as Record<string, unknown>) : {};
  return {
    status: response.status,
    type: typeof problem["type"] === "string" ? problem["type"] : undefined,
    reasonCode: typeof problem["reasonCode"] === "string" ? problem["reasonCode"] : undefined,
    errors: typeof problem["errors"] === "object" ? (problem["errors"] as Record<string, unknown>) : undefined,
    title: typeof problem["title"] === "string" ? problem["title"] : undefined,
    body: parsed,
    etag: response.headers.get("ETag"),
  };
}

function withFake(options: Partial<FakeAdminOptions> = {}) {
  const fake = fakeAdminServer({ tenantId, ...options });
  server.use(...fake.handlers);
  return fake;
}

const viewing = (sessionId: string = session, tenant: string = tenantId) => ({ "X-Impersonate-Tenant": tenant, "X-Impersonation-Session": sessionId });
const asOperator = (extra: Partial<FakeAdminOptions> = {}) => withFake({ caller: "operator", sessions: [liveSession(1)], ...extra });
const type = (slug: string) => testProblemType(slug);

describe("fakeAdminServer: the middleware", () => {
  it("refuses a session header without the impersonation header, from anyone", async () => {
    withFake({ caller: "signedOut" });
    const answer = await call("GET", "/api/admin/overview", { headers: { "X-Impersonation-Session": session } });
    expect([answer.status, answer.type]).toEqual([403, type("forbidden")]);
  });

  it("refuses the impersonation header from a dealership user", async () => {
    withFake({ caller: "dealerAdmin" });
    const answer = await call("GET", "/api/admin/overview", { headers: viewing() });
    expect([answer.status, answer.title]).toEqual([403, "Impersonation is only available to platform operators."]);
  });

  it("answers 401 when nobody is signed in", async () => {
    withFake({ caller: "signedOut" });
    expect((await call("GET", "/api/settings")).status).toBe(401);
  });

  it.each(["Suspended", "Closed"] as const)("refuses a dealership user of a %s dealer: tenant-access-denied", async (status) => {
    withFake({ caller: "dealerAdmin", status });
    const answer = await call("GET", "/api/admin/overview");
    expect([answer.status, answer.type]).toEqual([403, type("tenant-access-denied")]);
  });

  it("refuses staff without the header outside /ops: tenant-access-denied (also /api/settings)", async () => {
    asOperator();
    expect((await call("GET", "/api/admin/overview")).type).toBe(type("tenant-access-denied"));
    expect((await call("GET", "/api/settings")).type).toBe(type("tenant-access-denied"));
  });

  it.each([
    ["not a GUID", "not-a-guid"],
    ["two values", `${tenantId}, ${tenantId}`],
    ["the empty GUID", "00000000-0000-0000-0000-000000000000"],
  ])("refuses a tenant header that is %s: 400", async (_, value) => {
    asOperator();
    const answer = await call("GET", "/api/admin/overview", { headers: { "X-Impersonate-Tenant": value, "X-Impersonation-Session": session } });
    expect([answer.status, answer.type]).toEqual([400, type("validation-failed")]);
  });

  it("lets another dealer's request fall through; unknownDealerHandlers answer it 404", async () => {
    server.use(...unknownDealerHandlers());
    const fake = asOperator();
    const answer = await call("GET", "/api/admin/overview", { headers: viewing(session, otherTenant) });
    expect([answer.status, answer.type]).toEqual([404, type("not-found")]);
    expect(fake.requests).toEqual([]);
    expect((await call("GET", "/api/admin/overview", { headers: viewing() })).status).toBe(200);
  });

  it("refuses an impersonated write to a Closed dealer with tenant-closed, before the session is checked", async () => {
    asOperator({ status: "Closed" });
    const answer = await call("PUT", "/api/settings/sms.enabled", { headers: viewing(fakeSessionId(99)), body: { rooftopId: store, value: "false" } });
    expect([answer.status, answer.reasonCode]).toEqual([403, "tenant-closed"]);
  });

  it.each([
    ["the key write", "PUT", `/api/admin/connections/${adminConnection(1).id}/secret`, { credentials: { twilioAuthToken: "test-token-not-real" } }],
    ["the clear", "DELETE", `/api/settings/sms.enabled?rooftopId=${store}`, undefined],
  ])("refuses %s with the headers: 403 Impersonation is read-only (before antiforgery)", async (_, method, path, body) => {
    const fake = asOperator({ connections: [adminConnection(1)] });
    const answer = await call(method, path, { headers: { ...viewing(), "If-Match": '"AAAA"' }, body, csrf: false });
    expect([answer.status, answer.type, answer.title, answer.reasonCode]).toEqual([403, type("forbidden"), "Impersonation is read-only.", undefined]);
    expect(fake.impersonatedRequests().map((r) => r.method)).toEqual([method]);
  });

  it("refuses the marked write with the tenant header alone", async () => {
    asOperator();
    const answer = await call("PUT", "/api/settings/sms.enabled", { headers: { "X-Impersonate-Tenant": tenantId }, body: { rooftopId: store, value: "false" } });
    expect([answer.status, answer.title]).toEqual([403, "Impersonation is read-only."]);
  });

  it.each([
    ["impersonation-invalid (malformed)", [liveSession(1)], "not-a-session", "impersonation-invalid"],
    ["impersonation-invalid (unknown)", [liveSession(1)], fakeSessionId(42), "impersonation-invalid"],
    ["impersonation-invalid (another staff member's)", [liveSession(1, fakeServerNow, { mine: false })], session, "impersonation-invalid"],
    ["impersonation-invalid (not started)", [liveSession(1, fakeServerNow, { startedAt: minutes(5) })], session, "impersonation-invalid"],
    ["impersonation-ended", [liveSession(1, fakeServerNow, { endedAt: minutes(-1) })], session, "impersonation-ended"],
    ["impersonation-expired", [liveSession(1, fakeServerNow, { expiresAt: minutes(0) })], session, "impersonation-expired"],
  ])("refuses a session that is not valid: %s", async (_, sessions, header, code) => {
    asOperator({ sessions });
    const answer = await call("GET", "/api/admin/overview", { headers: viewing(header) });
    expect([answer.status, answer.type, answer.reasonCode]).toEqual([403, type("forbidden"), code]);
  });

  it("refuses the caller's own session of a Closed dealer with tenant-closed (reads too)", async () => {
    asOperator({ status: "Closed" });
    expect((await call("GET", "/api/settings", { headers: viewing() })).reasonCode).toBe("tenant-closed");
  });

  it("checks an ended session before its expiry", async () => {
    asOperator({ sessions: [liveSession(1, fakeServerNow, { endedAt: minutes(-30), expiresAt: minutes(-20) })] });
    expect((await call("GET", "/api/admin/overview", { headers: viewing() })).reasonCode).toBe("impersonation-ended");
  });

  it("sees a session ended elsewhere on the next request", async () => {
    const fake = asOperator();
    expect((await call("GET", "/api/admin/overview", { headers: viewing() })).status).toBe(200);
    fake.endSession(session);
    expect((await call("GET", "/api/admin/overview", { headers: viewing() })).reasonCode).toBe("impersonation-ended");
  });
});

describe("fakeAdminServer: antiforgery and the permission filters", () => {
  it("refuses a write without the antiforgery token: 400, after the middleware", async () => {
    withFake();
    const answer = await call("PUT", "/api/settings/sms.enabled", { body: { rooftopId: store, value: "false" }, csrf: false });
    expect([answer.status, answer.type]).toEqual([400, type("antiforgery-invalid")]);
  });

  it("refuses /api/admin to a dealership user who is not an administrator", async () => {
    withFake({ caller: "dealerUser" });
    const answer = await call("GET", "/api/admin/overview");
    expect([answer.status, answer.type]).toEqual([403, type("forbidden")]);
    expect((await call("GET", "/api/settings")).status).toBe(200);
  });

  it("refuses bare impersonation (no session) on /api/admin and /api/settings", async () => {
    asOperator();
    const header = { "X-Impersonate-Tenant": tenantId };
    expect((await call("GET", "/api/admin/overview", { headers: header })).type).toBe(type("forbidden"));
    expect((await call("GET", "/api/settings", { headers: header })).type).toBe(type("forbidden"));
  });

  it("lets a valid session read the area and records the headers", async () => {
    const fake = asOperator();
    const answer = await call("GET", "/api/admin/overview", { headers: viewing() });
    expect(answer.status).toBe(200);
    expect(fake.requests).toEqual([
      { method: "GET", path: "/api/admin/overview", query: "", tenantHeader: tenantId, sessionHeader: session, impersonated: true },
    ]);
  });
});

describe("fakeAdminServer: /api/admin handlers", () => {
  it("answers the overview with the name and stores", async () => {
    withFake({ name: "Example Motors Group", rooftops: [{ rooftopId: store, name: "Example Motors North" }] });
    const answer = await call("GET", "/api/admin/overview");
    expect(answer.body).toMatchObject({ name: "Example Motors Group", status: "Active", rooftops: [{ rooftopId: store, name: "Example Motors North" }] });
  });

  it("refuses usage for a store of another dealer: 404", async () => {
    withFake();
    const answer = await call("GET", `/api/admin/usage?rooftopId=${otherStore}`);
    expect([answer.status, answer.title]).toEqual([404, "The rooftop was not found."]);
  });

  it("answers entitlements as the server does: current and future periods only, by key, start, group first", async () => {
    const period = (key: string, value: string, rooftopId: string | null, effectiveFrom: string, effectiveTo: string | null) => ({
      key,
      value,
      rooftopId,
      effectiveFrom,
      effectiveTo,
    });
    withFake({
      entitlements: [
        period("sms.monthlyAllowance", "15000", null, "2027-01-01T00:00:00Z", null),
        period("sms.included", "true", store, "2026-01-01T00:00:00Z", null),
        period("sms.monthlyAllowance", "10000", null, "2026-01-01T00:00:00Z", "2027-01-01T00:00:00Z"),
        // Ended exactly now and before: left out.
        period("email.included", "true", null, "2026-01-01T00:00:00Z", fakeServerNow.toISOString()),
        period("email.included", "true", null, "2025-01-01T00:00:00Z", "2025-06-01T00:00:00Z"),
        // A cancelled scheduled change (ended at its own future start): still sent.
        period("email.monthlyAllowance", "500", null, "2027-02-01T00:00:00Z", "2027-02-01T00:00:00Z"),
        period("sms.included", "true", null, "2026-01-01T00:00:00Z", null),
      ],
    });
    const body = (await call("GET", "/api/admin/entitlements")).body as { key: string; rooftopId: string | null; effectiveFrom: string }[];
    expect(body.map((e) => `${e.key}|${e.rooftopId ?? "group"}|${e.effectiveFrom.slice(0, 10)}`)).toEqual([
      "email.monthlyAllowance|group|2027-02-01",
      "sms.included|group|2026-01-01",
      `sms.included|${store}|2026-01-01`,
      "sms.monthlyAllowance|group|2026-01-01",
      "sms.monthlyAllowance|group|2027-01-01",
    ]);
  });

  it("answers approved lead sources by the day of approval", async () => {
    withFake({
      leadSources: [
        { leadSourceId: "00000000-0000-4000-8000-0000000000b2", leadSourceName: "Example Leads B", approvedAt: "2026-11-02T10:00:00Z" },
        { leadSourceId: "00000000-0000-4000-8000-0000000000b1", leadSourceName: "Example Leads A", approvedAt: "2026-10-01T10:00:00Z" },
      ],
    });
    const body = (await call("GET", "/api/admin/lead-sources")).body as { leadSourceName: string }[];
    expect(body.map((s) => s.leadSourceName)).toEqual(["Example Leads A", "Example Leads B"]);
  });

  it("answers usage by store: the group first, then each store, each with both channels", async () => {
    withFake();
    const none = (channel: string) => ({
      channel,
      periodStart: "2026-12-01",
      units: 0,
      allowance: null,
      unlimited: true,
      blocksAtAllowance: false,
      crossed80At: null,
      crossed100At: null,
    });
    // Nothing in the contract: both channels come back, "unlimited" (the server's AllowanceTerms.Unlimited for a channel not included).
    expect((await call("GET", "/api/admin/usage/stores")).body).toEqual([
      { rooftopId: null, usage: [none("Sms"), none("Email")] },
      { rooftopId: store, usage: [none("Sms"), none("Email")] },
    ]);
  });

  it("answers usage terms from the contract and the account mode, as the server does", async () => {
    const period = (key: string, value: string, rooftopId: string | null = null) => ({ key, value, rooftopId, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null });
    // Given as the server could send it: managed texting blocks at its allowance; the dealer-owned email never does.
    const given = [
      { channel: "Sms" as const, periodStart: "2026-12-01", units: 812, allowance: 1000, unlimited: false, blocksAtAllowance: true, crossed80At: minutes(-60), crossed100At: null },
      { channel: "Email" as const, periodStart: "2026-12-01", units: 30, allowance: 500, unlimited: false, blocksAtAllowance: false, crossed80At: null, crossed100At: null },
    ];
    withFake({
      rooftops: [{ rooftopId: store, name: "Example Motors North" }, { rooftopId: fakeRooftopId(2), name: "Example Motors South" }],
      channels: [
        { channel: "Sms", accountMode: "Managed", live: false },
        { channel: "Email", accountMode: "DealerOwned", live: false },
      ],
      entitlements: [
        period("sms.included", "true"),
        period("sms.monthlyAllowance", "10000"),
        period("sms.monthlyAllowance", "0", store),
        period("email.included", "true"),
        period("email.monthlyAllowance", "500"),
      ],
      usage: { [fakeRooftopId(2)]: given },
    });
    const body = (await call("GET", "/api/admin/usage/stores")).body as { rooftopId: string | null; usage: { channel: string; allowance: number | null; unlimited: boolean; blocksAtAllowance: boolean }[] }[];
    const terms = body.map((u) => u.usage.map((v) => `${v.channel}:${String(v.allowance)}:${String(v.unlimited)}:${String(v.blocksAtAllowance)}`));
    expect(terms).toEqual([
      // Group: managed texting blocks at its allowance; dealer-owned email never blocks.
      ["Sms:10000:false:true", "Email:500:false:false"],
      // A store with 0: no limit.
      ["Sms:null:true:false", "Email:500:false:false"],
      // A unit given in `usage`: as given.
      ["Sms:1000:false:true", "Email:500:false:false"],
    ]);
    expect((await call("GET", `/api/admin/usage?rooftopId=${store}`)).body).toEqual(body[1]?.usage);
  });

  it("answers an allowance it cannot read as the server does: no allowance, not unlimited, never blocking", async () => {
    const period = (key: string, value: string) => ({ key, value, rooftopId: null, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null });
    withFake({
      channels: [
        { channel: "Sms", accountMode: "Managed", live: false },
        { channel: "Email", accountMode: "Managed", live: false },
      ],
      // Texting included with a malformed allowance; email outside the contract with one too large for an int.
      entitlements: [period("sms.included", "true"), period("sms.monthlyAllowance", "12a"), period("email.monthlyAllowance", "2147483648")],
    });
    const body = (await call("GET", "/api/admin/usage/stores")).body as { usage: { channel: string; allowance: number | null; unlimited: boolean; blocksAtAllowance: boolean }[] }[];
    expect(body[0]?.usage.map((v) => [v.channel, v.allowance, v.unlimited, v.blocksAtAllowance])).toEqual([
      ["Sms", null, false, false],
      ["Email", null, false, false],
    ]);
  });

  it("answers usage by store with the stores by name, then id", async () => {
    withFake({
      rooftops: [
        { rooftopId: fakeRooftopId(3), name: "Example Motors South" },
        { rooftopId: fakeRooftopId(2), name: "Example Motors North" },
        { rooftopId: fakeRooftopId(1), name: "Example Motors North" },
      ],
    });
    const body = (await call("GET", "/api/admin/usage/stores")).body as { rooftopId: string | null }[];
    expect(body.map((u) => u.rooftopId)).toEqual([null, fakeRooftopId(1), fakeRooftopId(2), fakeRooftopId(3)]);
  });

  it("refuses a history take below 1, cuts one above 200 to 200 and defaults to 50", async () => {
    const history = Array.from({ length: 250 }, (_, i) => ({
      at: minutes(-i),
      action: "Update",
      entityType: "TenantSetting",
      actor: "Dana Example",
      what: "Setting" as const,
      settingKey: "sms.enabled",
      rooftopId: store,
      person: null,
    }));
    withFake({ history });
    const refused = await call("GET", "/api/admin/history?take=0");
    expect([refused.status, refused.errors]).toEqual([400, { take: "From 1 to 200." }]);
    expect((await call("GET", "/api/admin/history?take=500")).body).toHaveLength(200);
    expect((await call("GET", "/api/admin/history")).body).toHaveLength(50);
  });
});

describe("fakeAdminServer: the key write", () => {
  const twilio = adminConnection(1, { rowVersion: "AAAAAAAAB9E=" });
  const managed = adminConnection(2, { ownership: "Managed", rowVersion: "AAAAAAAAB9F=" });
  const put = (id: string, body: unknown, ifMatch?: string) =>
    call("PUT", `/api/admin/connections/${id}/secret`, { body, headers: ifMatch === undefined ? {} : { "If-Match": ifMatch } });
  const token = { credentials: { twilioAuthToken: "test-token-not-real-7890" } };

  it("refuses missing credentials first: 400 credentials", async () => {
    withFake({ connections: [twilio] });
    expect((await put(twilio.id, { credentials: null })).errors).toEqual({ credentials: "Required." });
  });

  it("refuses a missing If-Match with 428 and a malformed one with 412", async () => {
    withFake({ connections: [twilio] });
    expect((await put(twilio.id, token)).status).toBe(428);
    expect((await put(twilio.id, token, "AAAAAAAAB9E=")).status).toBe(412);
  });

  it("answers 404 for a managed or unknown connection", async () => {
    withFake({ connections: [twilio, managed] });
    expect((await put(managed.id, token, '"AAAAAAAAB9F="')).status).toBe(404);
    expect((await put(adminConnection(3).id, token, '"AAAA"')).status).toBe(404);
  });

  it("refuses another provider's field and a blank token: 400 on the field", async () => {
    withFake({ connections: [twilio] });
    expect((await put(twilio.id, { credentials: { sendGridApiKey: "test-key-not-real" } }, '"AAAAAAAAB9E="')).errors).toHaveProperty(["credentials.sendGridApiKey"]);
    expect((await put(twilio.id, { credentials: { twilioAuthToken: " " } }, '"AAAAAAAAB9E="')).errors).toHaveProperty(["credentials.twilioAuthToken"]);
  });

  it("refuses a stale version: 412", async () => {
    withFake({ connections: [twilio] });
    expect((await put(twilio.id, token, '"AAAAAAAAAAA="')).status).toBe(412);
  });

  it("passes on a provider refusal as 400 credentials with the new ETag", async () => {
    const fake = withFake({ connections: [twilio] });
    fake.refuseNextKeys("twilio-auth-failed");
    const answer = await put(twilio.id, token, '"AAAAAAAAB9E="');
    expect([answer.status, answer.errors]).toEqual([400, { credentials: "twilio-auth-failed" }]);
    expect(answer.etag).toBe(`"${fake.connections()[0]?.rowVersion ?? ""}"`);
  });

  it("answers keys of another account with 409 account-changed and the new ETag", async () => {
    const fake = withFake({ connections: [twilio] });
    fake.nextKeysFromAnotherAccount();
    const answer = await put(twilio.id, token, '"AAAAAAAAB9E="');
    expect([answer.status, answer.reasonCode]).toEqual([409, "account-changed"]);
    expect(answer.etag).not.toBeNull();
  });

  it("saves keys: 204 with an ETag; the hint is the last four characters", async () => {
    const fake = withFake({ connections: [twilio] });
    const answer = await put(twilio.id, token, '"AAAAAAAAB9E="');
    expect(answer.status).toBe(204);
    expect(fake.connections()[0]?.secretHint).toBe("7890");
  });

  // Plan 7 Task 8: the fake matches the real key write.
  const at = '"AAAAAAAAB9E="';

  it("checks every given field's shape and the key pair rule with the server's sentences", async () => {
    withFake({ connections: [twilio] });
    expect((await put(twilio.id, { credentials: { twilioAuthToken: "x".repeat(513) } }, at)).errors).toEqual({ "credentials.twilioAuthToken": "At most 512 characters." });
    expect((await put(twilio.id, { credentials: { twilioAuthToken: "test-token-not-real", twilioApiKeySid: " sid" } }, at)).errors).toEqual({
      "credentials.twilioApiKeySid": "Must not contain control characters or start or end with whitespace.",
    });
    expect((await put(twilio.id, { credentials: { twilioAuthToken: "test-token-not-real", twilioApiKeySid: "SIDNOTREAL1" } }, at)).errors).toEqual({
      "credentials.twilioApiKeySecret": "The API key SID and secret go together.",
    });
    expect((await put(twilio.id, { credentials: { twilioApiKeySid: "SIDNOTREAL1", twilioApiKeySecret: "not-a-real-secret" } }, at)).errors).toEqual({
      "credentials.twilioAuthToken": "Required: Twilio signs webhooks with the auth token, even when sends use an API key.",
    });
  });

  it("refuses a space inside a key as the provider would: 400 credentials with the new ETag, not a shape error", async () => {
    const fake = withFake({ connections: [twilio] });
    const answer = await put(twilio.id, { credentials: { twilioAuthToken: "not a real token" } }, at);
    expect([answer.status, answer.errors]).toEqual([400, { credentials: "twilio-auth-failed" }]);
    expect(answer.etag).toBe(`"${fake.connections()[0]?.rowVersion ?? ""}"`);
  });

  it("hides the ending of a key of 8 characters or fewer", async () => {
    const fake = withFake({ connections: [twilio] });
    expect((await put(twilio.id, { credentials: { twilioAuthToken: "notreal1" } }, at)).status).toBe(204);
    expect(fake.connections()[0]?.secretHint).toBe("****");
  });

  it("records the caller's display name as who set the key", async () => {
    const fake = withFake({ connections: [twilio], callerName: "Robin Sample" });
    await put(twilio.id, token, at);
    expect(fake.connections()[0]?.secretSetBy).toBe("Robin Sample");
  });

  it("shows a refusal code the dealer list does not pass through as provider-error, and answers the raw code", async () => {
    const fake = withFake({ connections: [twilio] });
    fake.refuseNextKeys("twilio-http-400");
    const answer = await put(twilio.id, token, at);
    expect(answer.errors).toEqual({ credentials: "twilio-http-400" });
    expect(fake.connections()[0]?.lastErrorCode).toBe("provider-error");
  });

  it("accepts a first key for another account, and records account-changed with the server's title once a key is stored", async () => {
    const first = adminConnection(4, { rowVersion: "AAAAAAAAB9E=", status: "Draft", secretHint: null, secretSetAt: null, secretSetBy: null, lastVerifiedAt: null });
    const fake = withFake({ connections: [first] });
    fake.nextKeysFromAnotherAccount();
    expect((await put(first.id, token, at)).status).toBe(204);
    fake.nextKeysFromAnotherAccount();
    const answer = await put(first.id, token, `"${fake.connections()[0]?.rowVersion ?? ""}"`);
    expect([answer.status, answer.reasonCode, answer.title]).toEqual([
      409,
      "account-changed",
      "These keys belong to another provider account than the connected one. Contact DealerDynamo support to change accounts.",
    ]);
    expect(fake.connections()[0]?.lastErrorCode).toBe("account-changed");
  });

  it("refuses a Twilio connection without an Account SID after the shape and version checks (PutDealerSecretAsync's order)", async () => {
    withFake({ connections: [twilio], twilioWithoutAccountSid: [twilio.id] });
    expect((await put(twilio.id, { credentials: { twilioAuthToken: " " } }, at)).errors).toHaveProperty(["credentials.twilioAuthToken"]);
    expect((await put(twilio.id, token, '"AAAAAAAAAAA="')).status).toBe(412);
    const answer = await put(twilio.id, token, at);
    expect([answer.status, answer.errors, answer.etag]).toEqual([400, { "config.accountSid": "The connection's config does not name the dealer's Twilio account." }, null]);
  });

  it("answers a collision back to Active with 409 without a reason code or an ETag, and stores nothing", async () => {
    const failed = adminConnection(5, { rowVersion: "AAAAAAAAB9E=", status: "AuthFailed" });
    const fake = withFake({ connections: [failed] });
    fake.nextKeysCollide();
    const answer = await put(failed.id, token, at);
    expect([answer.status, answer.reasonCode, answer.etag]).toEqual([409, undefined, null]);
    expect(fake.connections()[0]).toEqual(failed);
  });

  it("keeps a Draft as Draft and brings AuthFailed back to Active", async () => {
    const draft = adminConnection(6, { rowVersion: "AAAAAAAAB9E=", status: "Draft" });
    const failed = adminConnection(7, { rowVersion: "AAAAAAAAB9F=", status: "AuthFailed", lastErrorCode: "twilio-auth-failed" });
    const fake = withFake({ connections: [draft, failed] });
    await put(draft.id, token, at);
    await put(failed.id, token, '"AAAAAAAAB9F="');
    expect(fake.connections().map((c) => [c.status, c.lastErrorCode])).toEqual([
      ["Draft", null],
      ["Active", null],
    ]);
  });
});

describe("fakeAdminServer: /api/settings", () => {
  it("refuses a list for a store outside the dealer: 404", async () => {
    withFake();
    expect((await call("GET", `/api/settings?rooftopId=${otherStore}`)).status).toBe(404);
  });

  it("lists every key with Dealer-tier editability", async () => {
    withFake();
    const views = (await call("GET", `/api/settings?rooftopId=${store}`)).body as { key: string; editable: boolean }[];
    expect(views.find((v) => v.key === "sms.enabled")?.editable).toBe(true);
    expect(views.find((v) => v.key === "TimeZone")?.editable).toBe(false);
  });

  const put = (key: string, body: unknown, ifMatch?: string) =>
    call("PUT", `/api/settings/${key}`, { body, headers: ifMatch === undefined ? {} : { "If-Match": ifMatch } });

  it.each([
    ["an unknown key: 400 key", "no.such.key", { value: "1" }, undefined, 400, { key: "Unknown setting." }],
    ["no value: 400 value", "sms.enabled", { rooftopId: store }, undefined, 400, { value: "Required." }],
    ["a store of another dealer: 404", "sms.enabled", { rooftopId: otherStore, value: "false" }, undefined, 404, undefined],
    ["a malformed If-Match: 412", "sms.enabled", { rooftopId: store, value: "false" }, "nope", 412, undefined],
    ["an Operator-tier key: 403", "TimeZone", { value: "Eastern Standard Time" }, undefined, 403, undefined],
    ["a store key at group level: 400 rooftopId", "sms.enabled", { value: "false" }, undefined, 400, { rooftopId: expect.any(String) as unknown }],
    ["a value out of range: 400 value", "LeadResponseSlaMinutes", { value: "0" }, undefined, 400, { value: expect.any(String) as unknown }],
    ["If-Match on a create: 412", "sms.enabled", { rooftopId: store, value: "false" }, '"AAAA"', 412, undefined],
  ])("refuses %s", async (_, key, body, ifMatch, status, errors) => {
    withFake();
    const answer = await put(key, body, ifMatch);
    expect(answer.status).toBe(status);
    if (errors !== undefined) expect(answer.errors).toEqual(errors);
  });

  it("asks for If-Match once the row exists (428) and refuses a stale one (412)", async () => {
    const row = settingRow("sms.enabled", "true", store);
    withFake({ settings: [row] });
    expect((await put("sms.enabled", { rooftopId: store, value: "false" })).status).toBe(428);
    expect((await put("sms.enabled", { rooftopId: store, value: "false" }, '"AAAA"')).status).toBe(412);
    const saved = await put("sms.enabled", { rooftopId: store, value: "false" }, `"${row.rowVersion}"`);
    expect(saved.status).toBe(204);
    expect(saved.etag).not.toBeNull();
  });

  it("lets a valid session change a setting, as the dealer's tier", async () => {
    const fake = asOperator();
    expect((await put("sms.enabled", { rooftopId: store, value: "false" }, undefined).then((a) => a.status))).toBe(403);
    const answer = await call("PUT", "/api/settings/sms.enabled", { headers: viewing(), body: { rooftopId: store, value: "false" } });
    expect(answer.status).toBe(204);
    const refused = await call("PUT", "/api/settings/TimeZone", { headers: viewing(), body: { value: "Eastern Standard Time" } });
    expect(refused.status).toBe(403);
    expect(fake.settingRows()).toHaveLength(1);
  });

  const clear = (key: string, rooftopId: string | null, ifMatch?: string) =>
    call("DELETE", `/api/settings/${key}${rooftopId === null ? "" : `?rooftopId=${rooftopId}`}`, {
      headers: ifMatch === undefined ? {} : { "If-Match": ifMatch },
    });

  it.each([
    ["an unknown key: 400 key", "no.such.key", store, '"AAAA"', 400],
    ["no rooftopId: 400 rooftopId", "sms.enabled", null, '"AAAA"', 400],
    ["the empty GUID: 400 rooftopId", "sms.enabled", "00000000-0000-0000-0000-000000000000", '"AAAA"', 400],
    ["a store of another dealer: 404", "sms.enabled", otherStore, '"AAAA"', 404],
    ["a malformed If-Match: 412", "sms.enabled", store, "nope", 412],
    ["no If-Match, before the tier check (an Operator key): 428", "TimeZone", store, undefined, 428],
    ["no If-Match, before the row check (no store value): 428", "sms.enabled", store, undefined, 428],
    ["an Operator-tier key: 403", "TimeZone", store, '"AAAA"', 403],
    ["no store value: 404", "sms.enabled", store, '"AAAA"', 404],
  ])("refuses a clear with %s", async (_, key, rooftopId, ifMatch, status) => {
    withFake();
    expect((await clear(key, rooftopId, ifMatch)).status).toBe(status);
  });

  it("refuses a stale clear (412) and clears with the right version: 204 without an ETag", async () => {
    const row = settingRow("sms.enabled", "false", store);
    const fake = withFake({ settings: [row] });
    expect((await clear("sms.enabled", store, '"AAAA"')).status).toBe(412);
    const answer = await clear("sms.enabled", store, `"${row.rowVersion}"`);
    expect([answer.status, answer.etag]).toEqual([204, null]);
    expect(fake.settingRows()).toEqual([]);
  });
});

describe("fakeAdminServer: impersonation sessions", () => {
  const base = `/ops/tenants/${tenantId}/impersonation`;

  it("refuses the session routes with the impersonation header, and to dealership users", async () => {
    asOperator();
    expect((await call("GET", base, { headers: { "X-Impersonate-Tenant": tenantId } })).status).toBe(403);
    server.resetHandlers();
    withFake({ caller: "dealerAdmin" });
    expect((await call("GET", base)).status).toBe(403);
  });

  it("lists open sessions newest first, without the reason; none for a Closed dealer; 404 for an unknown dealer", async () => {
    const fake = asOperator({
      sessions: [
        liveSession(1, fakeServerNow, { startedAt: minutes(-20) }),
        liveSession(2, fakeServerNow, { startedAt: minutes(-5), mine: false }),
        liveSession(3, fakeServerNow, { endedAt: minutes(-1) }),
        liveSession(4, fakeServerNow, { expiresAt: minutes(-1) }),
      ],
    });
    expect((await call("GET", base)).body).toEqual([
      { sessionId: fakeSessionId(2), startedAt: minutes(-5), expiresAt: minutes(20), mine: false },
      { sessionId: fakeSessionId(1), startedAt: minutes(-20), expiresAt: minutes(20), mine: true },
    ]);
    server.use(...unknownDealerHandlers());
    expect((await call("GET", `/ops/tenants/${otherTenant}/impersonation`)).status).toBe(404);
    server.use(...fake.handlers);
    fake.setStatus("Closed");
    expect((await call("GET", base)).body).toEqual([]);
  });

  it("checks the reason before the dealer when starting", async () => {
    server.use(...unknownDealerHandlers());
    asOperator();
    const answer = await call("POST", `/ops/tenants/${otherTenant}/impersonation`, { body: { reason: "  " } });
    expect([answer.status, answer.errors]).toEqual([400, { reason: "Required, 1 to 500 characters." }]);
    expect((await call("POST", `/ops/tenants/${otherTenant}/impersonation`, { body: { reason: "Help" } })).status).toBe(404);
    expect((await call("POST", base, { body: { reason: "x".repeat(501) } })).status).toBe(400);
  });

  it("refuses to start for a Closed dealer: 409 tenant-closed; starts otherwise: 201, 30 minutes", async () => {
    const fake = asOperator({ status: "Closed" });
    expect((await call("POST", base, { body: { reason: "Help" } })).type).toBe(type("tenant-closed"));
    fake.setStatus("Active");
    const started = await call("POST", base, { body: { reason: "Help" } });
    expect(started.status).toBe(201);
    expect(started.body).toMatchObject({ expiresAt: minutes(30) });
  });

  it.each([
    ["an unknown session: 404", [liveSession(1)], fakeSessionId(9), "Active", 404, undefined],
    ["another staff member's: 403", [liveSession(1, fakeServerNow, { mine: false })], session, "Active", 403, undefined],
    ["an ended one: 409", [liveSession(1, fakeServerNow, { endedAt: minutes(-1) })], session, "Active", 409, "impersonation-expired"],
    ["an expired one: 409", [liveSession(1, fakeServerNow, { expiresAt: minutes(0) })], session, "Active", 409, "impersonation-expired"],
    ["one 8 hours old: 409", [liveSession(1, fakeServerNow, { startedAt: minutes(-480), expiresAt: minutes(10) })], session, "Active", 409, "impersonation-expired"],
    ["one of a Closed dealer: 409 tenant-closed", [liveSession(1)], session, "Closed", 409, "tenant-closed"],
  ] as const)("refuses to renew %s", async (_, sessions, id, status, code, slug) => {
    asOperator({ sessions: [...sessions], status });
    const answer = await call("POST", `${base}/${id}/renew`);
    expect(answer.status).toBe(code);
    if (slug !== undefined) expect(answer.type).toBe(type(slug));
  });

  it("renews to 30 minutes from now, never past 8 hours from the start", async () => {
    const fake = asOperator({ sessions: [liveSession(1), liveSession(2, fakeServerNow, { startedAt: minutes(-470) })] });
    expect((await call("POST", `${base}/${session}/renew`)).body).toEqual({ expiresAt: minutes(30) });
    expect((await call("POST", `${base}/${fakeSessionId(2)}/renew`)).body).toEqual({ expiresAt: minutes(10) });
    expect(fake.sessions().map((s) => s.expiresAt)).toEqual([minutes(30), minutes(10)]);
  });

  it("ends a session: 204, also when already ended; 404 when unknown", async () => {
    const fake = asOperator({ sessions: [liveSession(1, fakeServerNow, { mine: false })] });
    expect((await call("DELETE", `${base}/${session}`)).status).toBe(204);
    expect((await call("DELETE", `${base}/${session}`)).status).toBe(204);
    expect((await call("DELETE", `${base}/${fakeSessionId(9)}`)).status).toBe(404);
    expect(fake.sessions()[0]?.endedAt).toBe(fakeServerNow.toISOString());
  });
});

describe("fakeAdminServer: session routes for view as dealer (Task 10)", () => {
  const base = `/ops/tenants/${tenantId}/impersonation`;
  const dateOf = async (method: string, path: string, body?: unknown) => {
    const init: RequestInit = { method, headers: { "X-CSRF-TOKEN": testAntiforgeryToken, "Content-Type": "application/json" } };
    if (body !== undefined) init.body = JSON.stringify(body);
    return (await fetch(new URL(path, globalThis.location.origin), init)).headers.get("Date");
  };

  it("sends the server's clock in a Date header on every session route, as Kestrel does", async () => {
    let clock = fakeServerNow.getTime();
    asOperator({ now: () => new Date(clock) });
    expect(await dateOf("GET", base)).toBe(fakeServerNow.toUTCString());
    clock += 90_000;
    expect(await dateOf("POST", base, { reason: "Help" })).toBe(new Date(clock).toUTCString());
    expect(await dateOf("POST", `${base}/${session}/renew`)).toBe(new Date(clock).toUTCString());
    expect(await dateOf("DELETE", `${base}/${session}`)).toBe(new Date(clock).toUTCString());
  });

  it("loses the answer of the next start after creating the session, once", async () => {
    const fake = asOperator({ sessions: [] });
    fake.loseNextStartResponse();
    await expect(call("POST", base, { body: { reason: "Help" } })).rejects.toThrow();
    expect(fake.sessions()).toEqual([expect.objectContaining({ mine: true, reason: "Help", endedAt: null })]);
    expect((await call("POST", base, { body: { reason: "Again" } })).status).toBe(201);
    expect(fake.sessions()).toHaveLength(2);
  });

  it("moves a session's expiry, as a renewal in another tab does", async () => {
    const fake = asOperator();
    fake.setSessionExpiry(session, minutes(45));
    expect((await call("GET", base)).body).toEqual([expect.objectContaining({ sessionId: session, expiresAt: minutes(45) })]);
  });

  it("makes a session another staff member's: listed as not mine, refused as impersonation-invalid", async () => {
    const fake = asOperator();
    fake.setSessionMine(session, false);
    expect((await call("GET", base)).body).toEqual([expect.objectContaining({ mine: false })]);
    expect((await call("GET", "/api/admin/overview", { headers: viewing(session) })).reasonCode).toBe("impersonation-invalid");
  });

  it("answers a renew or an end that meets a change at the same moment with 409, changing nothing, once", async () => {
    const fake = asOperator();
    fake.raceNext("renew");
    const renew = await call("POST", `${base}/${session}/renew`);
    expect([renew.status, renew.type]).toEqual([409, type("impersonation-expired")]);
    expect(fake.sessions()[0]?.expiresAt).toBe(minutes(20));
    expect((await call("POST", `${base}/${session}/renew`)).status).toBe(200);
    fake.raceNext("end");
    const end = await call("DELETE", `${base}/${session}`);
    expect([end.status, end.type]).toEqual([409, type("conflict")]);
    expect(fake.sessions()[0]?.endedAt).toBeNull();
    expect((await call("DELETE", `${base}/${session}`)).status).toBe(204);
  });
});

describe("fakeAdminServer: holding a request", () => {
  it("answers a held request only after release", async () => {
    const fake = withFake();
    const held = fake.hold("GET", "/api/admin/overview");
    let answered = false;
    const pending = call("GET", "/api/admin/overview").then((a) => {
      answered = true;
      return a;
    });
    await held.arrived;
    expect(answered).toBe(false);
    held.release();
    expect((await pending).status).toBe(200);
  });
});

describe("fakeAdminServer: fix round 1", () => {
  const base = `/ops/tenants/${tenantId}/impersonation`;

  it.each([
    ["starting a session", "POST", base, { reason: "Help" }],
    ["renewing", "POST", `${base}/${session}/renew`, undefined],
    ["ending", "DELETE", `${base}/${session}`, undefined],
  ])("refuses %s without the antiforgery token: 400, before anything else", async (_, method, path, body) => {
    const fake = asOperator();
    const answer = await call(method, path, { body, csrf: false });
    expect([answer.status, answer.type]).toEqual([400, type("antiforgery-invalid")]);
    expect(fake.sessions()).toEqual([expect.objectContaining({ sessionId: session, endedAt: null, expiresAt: minutes(20) })]);
  });

  it("refuses an /ops write carrying the header and no token with 400 antiforgery first, then 403 for the header", async () => {
    asOperator();
    const header = { "X-Impersonate-Tenant": tenantId };
    expect((await call("POST", base, { headers: header, body: { reason: "Help" }, csrf: false })).type).toBe(type("antiforgery-invalid"));
    expect((await call("POST", base, { headers: header, body: { reason: "Help" } })).type).toBe(type("forbidden"));
  });

  it("refuses a dealership user naming another dealer with 403, never falling through", async () => {
    server.use(...unknownDealerHandlers());
    const fake = withFake({ caller: "dealerAdmin" });
    const answer = await call("GET", "/api/admin/overview", { headers: viewing(session, otherTenant) });
    expect([answer.status, answer.title]).toEqual([403, "Impersonation is only available to platform operators."]);
    expect(fake.requests).toHaveLength(1);
  });

  it("unknownDealerHandlers refuse the session routes carrying the header with 403", async () => {
    server.use(...unknownDealerHandlers());
    const header = { "X-Impersonate-Tenant": otherTenant };
    const other = `/ops/tenants/${otherTenant}/impersonation`;
    expect((await call("GET", other, { headers: header })).status).toBe(403);
    expect((await call("POST", other, { headers: header, body: { reason: "Help" } })).status).toBe(403);
    expect((await call("POST", `${other}/${session}/renew`, { headers: header })).status).toBe(403);
    expect((await call("DELETE", `${other}/${session}`, { headers: header })).status).toBe(403);
    expect((await call("GET", other)).status).toBe(404);
  });

  it("answers a user of a Suspended dealer on /ops with tenant-access-denied, an Active one with forbidden", async () => {
    const fake = withFake({ caller: "dealerAdmin", status: "Suspended" });
    expect((await call("GET", base)).type).toBe(type("tenant-access-denied"));
    fake.setStatus("Active");
    expect((await call("GET", base)).type).toBe(type("forbidden"));
  });

  it("compares session ids ignoring case on renew and end", async () => {
    const fake = asOperator();
    expect((await call("POST", `${base}/${session.toUpperCase()}/renew`)).status).toBe(200);
    expect((await call("DELETE", `${base}/${session.toUpperCase()}`)).status).toBe(204);
    expect(fake.sessions()[0]?.endedAt).not.toBeNull();
  });

  it("refuses a dealership user whose roles do not cover every store", async () => {
    const second = fakeRooftopId(2);
    withFake({ caller: "dealerAdmin", everyStore: false, rooftops: [{ rooftopId: store, name: "North" }, { rooftopId: second, name: "South" }] });
    const admin = await call("GET", "/api/admin/overview");
    expect([admin.status, admin.type]).toEqual([403, type("forbidden")]);
    expect((await call("GET", `/api/settings?rooftopId=${store}`)).status).toBe(200);
    expect((await call("GET", `/api/settings?rooftopId=${second}`)).status).toBe(404);
    const group = await call("PUT", "/api/settings/QuietHoursStart", { body: { value: "09:00" } });
    expect([group.status, group.title]).toEqual([403, "Tenant-wide settings need crm.configure at every rooftop."]);
    expect((await call("PUT", "/api/settings/sms.enabled", { body: { rooftopId: second, value: "false" } })).status).toBe(404);
    expect((await call("DELETE", `/api/settings/sms.enabled?rooftopId=${second}`, { headers: { "If-Match": '"AAAA"' } })).status).toBe(404);
    expect((await call("PUT", "/api/settings/sms.enabled", { body: { rooftopId: store, value: "false" } })).status).toBe(204);
  });
});

describe("fakeAdminServer: fix round 2", () => {
  it("unknownDealerHandlers check the antiforgery token first on renew and end", async () => {
    server.use(...unknownDealerHandlers());
    const other = `/ops/tenants/${otherTenant}/impersonation`;
    const header = { "X-Impersonate-Tenant": otherTenant };
    expect((await call("POST", `${other}/${session}/renew`, { headers: header, csrf: false })).type).toBe(type("antiforgery-invalid"));
    expect((await call("DELETE", `${other}/${session}`, { csrf: false })).type).toBe(type("antiforgery-invalid"));
    expect((await call("DELETE", `${other}/${session}`)).status).toBe(404);
  });
});

describe("fakeAdminServer: the onboarding answer", () => {
  const stores = [
    { rooftopId: store, name: "Example Motors North" },
    { rooftopId: fakeRooftopId(2), name: "Example Motors South" },
  ];

  it("answers the server's shape by default, built from its stores", async () => {
    server.use(...fakeAdminServer({ tenantId, rooftops: stores }).handlers);
    const answer = await call("GET", "/api/admin/onboarding");
    expect(answer.status).toBe(200);
    expect(answer.body).toEqual(adminOnboarding(stores));
    // Never the empty answer the real server cannot send.
    expect((answer.body as { tracks: unknown[] }).tracks).toHaveLength(5);
  });

  it("builds the answer from the stored rows, and an answer given as is wins", async () => {
    const rows = [{ track: "SmsRooftop" as const, rooftopId: store, step: "number", status: "Done" as const, lastError: "number-already-assigned" }];
    server.use(...fakeAdminServer({ tenantId, rooftops: stores, onboardingRows: rows }).handlers);
    expect((await call("GET", "/api/admin/onboarding")).body).toEqual(adminOnboarding(stores, rows));
    server.use(...fakeAdminServer({ tenantId, rooftops: stores, onboarding: { tracks: [] }, onboardingRows: rows }).handlers);
    expect((await call("GET", "/api/admin/onboarding")).body).toEqual({ tracks: [] });
  });
});

describe("fakeAdminServer: settings as the server checks them (Task 7)", () => {
  const southStore = fakeRooftopId(2);
  const stores = [
    { rooftopId: store, name: "Example Motors North" },
    { rooftopId: southStore, name: "Example Motors South" },
  ];
  const period = (key: string, value: string, rooftopId: string | null = null) => ({
    key,
    value,
    rooftopId,
    effectiveFrom: "2026-01-01T00:00:00Z",
    effectiveTo: null,
  });
  const list = async (rooftopId: string | null) =>
    (await call("GET", `/api/settings${rooftopId === null ? "" : `?rooftopId=${rooftopId}`}`)).body as { key: string; value: string | null; source: string; editable: boolean; rowVersion: string | null }[];
  const put = (key: string, body: unknown, ifMatch?: string) =>
    call("PUT", `/api/settings/${key}`, { body, headers: ifMatch === undefined ? {} : { "If-Match": ifMatch } });
  const clear = (key: string, rooftopId: string, ifMatch: string) => call("DELETE", `/api/settings/${key}?rooftopId=${rooftopId}`, { headers: { "If-Match": ifMatch } });

  it("clamps a channel switch that is not in the contract, as EffectiveSettings does (default: not included)", async () => {
    withFake({ rooftops: stores, settings: [settingRow("email.enabled", "false", southStore)], entitlements: [period("sms.included", "true"), period("sms.included", "false", southStore)] });
    const north = await list(store);
    expect(north.find((v) => v.key === "sms.enabled")).toMatchObject({ value: "true", source: "default", editable: true });
    // No email period at all: the default is not included, so the switch reads off.
    expect(north.find((v) => v.key === "email.enabled")).toMatchObject({ value: "false", source: "entitlement-clamped", editable: true });
    const south = await list(southStore);
    // The store's own period wins over the group's.
    expect(south.find((v) => v.key === "sms.enabled")).toMatchObject({ value: "false", source: "entitlement-clamped" });
    // A store's own "off" is never shown as clamped.
    expect(south.find((v) => v.key === "email.enabled")).toMatchObject({ value: "false", source: "rooftop" });
  });

  it("stores the value as the server normalises it", async () => {
    const fake = withFake();
    expect((await put("QuietHoursStart", { rooftopId: store, value: " 9:30 " })).status).toBe(204);
    expect((await put("LeadResponseSlaMinutes", { value: "+30" })).status).toBe(204);
    expect((await put("sms.enabled", { rooftopId: store, value: "FALSE" })).status).toBe(204);
    expect(fake.settingRows().map((r) => [r.key, r.value])).toEqual([
      ["QuietHoursStart", "09:30"],
      ["LeadResponseSlaMinutes", "30"],
      ["sms.enabled", "false"],
    ]);
  });

  it.each([
    ["a start before 08:00", "QuietHoursStart", "07:59", "Quiet hours may only narrow the 08:00-21:00 window: the start must be from 08:00 and before 21:00."],
    ["a start at 21:00", "QuietHoursStart", "21:00", "Quiet hours may only narrow the 08:00-21:00 window: the start must be from 08:00 and before 21:00."],
    ["an end at 08:00", "QuietHoursEnd", "08:00", "Quiet hours may only narrow the 08:00-21:00 window: the end must be after 08:00 and at most 21:00."],
    ["a time that is not one", "QuietHoursEnd", "9pm", "Must be a time of day, HH:mm."],
    ["a template that is not an id", "AppointmentReminderTemplateId", "welcome", "Must be an id (a GUID)."],
    ["a sender name over 50 characters", "sms.senderName", "x".repeat(51), "At most 50 characters."],
    ["a tab in a one-line value", "sms.senderName", "Example\tMotors", "Control characters are not allowed."],
    ["a number with decimals", "AppointmentReminderHours", "1.5", "Must be a whole number."],
    ["a whole number beyond 32 bits", "AppointmentReminderHours", "3000000000", "Must be a whole number."],
    ["a 32-bit whole number out of range", "AppointmentReminderHours", "2147483647", "Must be between 1 and 720."],
  ])("refuses %s with the server's sentence", async (_, key, value, sentence) => {
    withFake();
    expect((await put(key, { value })).errors).toEqual({ value: sentence });
  });

  it("checks each end of the sending window against the other end in use at that level", async () => {
    withFake({ settings: [settingRow("QuietHoursEnd", "18:00"), settingRow("QuietHoursEnd", "12:00", store)] });
    // The store's own end applies at the store, the group's at the group.
    expect((await put("QuietHoursStart", { rooftopId: store, value: "12:00" })).errors).toEqual({
      value: "The start must be before the effective QuietHoursEnd (12:00); change the end first.",
    });
    expect((await put("QuietHoursStart", { rooftopId: store, value: "11:00" })).status).toBe(204);
    expect((await put("QuietHoursStart", { value: "18:30" })).errors).toEqual({
      value: "The start must be before the effective QuietHoursEnd (18:00); change the end first.",
    });
  });

  it("refuses a group value that leaves a store overriding only the other end without a window, naming the stores", async () => {
    withFake({ rooftops: stores, settings: [settingRow("QuietHoursEnd", "10:00", southStore), settingRow("QuietHoursEnd", "09:00", store)] });
    expect((await put("QuietHoursStart", { value: "10:00" })).errors).toEqual({
      value:
        "Rooftop Example Motors North, Example Motors South overrides only QuietHoursEnd; this tenant QuietHoursStart would leave its quiet-hours window empty or outside 08:00-21:00. Change that rooftop's QuietHoursEnd first.",
    });
  });

  it("checks the value a cleared store would follow against the store's other values", async () => {
    const start = settingRow("QuietHoursStart", "09:00", store);
    const fake = withFake({ settings: [settingRow("QuietHoursStart", "11:00"), start, settingRow("QuietHoursEnd", "10:00", store)] });
    const refused = await clear("QuietHoursStart", store, `"${start.rowVersion}"`);
    expect([refused.status, refused.errors]).toEqual([400, { value: "The start must be before the effective QuietHoursEnd (10:00); change the end first." }]);
    expect(fake.settingRows()).toHaveLength(3);
  });

  it("refuses a clear when the value the store would follow does not even have the right type", async () => {
    const own = settingRow("AppointmentReminderHours", "12", store);
    withFake({ settings: [settingRow("AppointmentReminderHours", "soon"), own] });
    expect((await clear("AppointmentReminderHours", store, `"${own.rowVersion}"`)).errors).toEqual({
      value: "The value this store would follow is not valid; change the group value first.",
    });
  });

  it("refuses every settings request at the filter to an administrator without crm.configure", async () => {
    const own = settingRow("sms.senderName", "North", store);
    withFake({ crmConfigure: false, settings: [own] });
    for (const answer of [await call("GET", "/api/settings"), await put("sms.senderName", { rooftopId: store, value: "N" }, `"${own.rowVersion}"`), await clear("sms.senderName", store, `"${own.rowVersion}"`)]) {
      expect([answer.status, answer.type, answer.title]).toEqual([403, type("forbidden"), "You do not have permission to do this."]);
    }
  });

  it("models an administrator with crm.configure at the first store only: another store 404, a group-wide value 403", async () => {
    withFake({ rooftops: stores, crmConfigure: "firstStore" });
    expect((await call("GET", "/api/admin/overview")).status).toBe(200);
    expect((await call("GET", `/api/settings?rooftopId=${store}`)).status).toBe(200);
    expect((await call("GET", `/api/settings?rooftopId=${southStore}`)).status).toBe(404);
    const group = await put("LeadResponseSlaMinutes", { value: "30" });
    expect([group.status, group.title]).toEqual([403, "Tenant-wide settings need crm.configure at every rooftop."]);
    expect((await put("LeadResponseSlaMinutes", { rooftopId: store, value: "30" })).status).toBe(204);
  });

  it("lets a test change the contract: the entitlements read and the clamp follow it", async () => {
    const fake = withFake({ entitlements: [period("sms.included", "true")] });
    expect((await list(store)).find((v) => v.key === "sms.enabled")?.source).toBe("default");
    fake.setEntitlements([period("sms.included", "false")]);
    expect((await list(store)).find((v) => v.key === "sms.enabled")?.source).toBe("entitlement-clamped");
    expect(((await call("GET", "/api/admin/entitlements")).body as { value: string }[]).map((e) => e.value)).toEqual(["false"]);
  });

  it("lets a test change, create or remove a stored value as someone else would, with a new version", async () => {
    const own = settingRow("sms.senderName", "North", store);
    const fake = withFake({ settings: [own] });
    fake.changeSettingElsewhere("sms.senderName", store, "North Two");
    const changed = (await list(store)).find((v) => v.key === "sms.senderName");
    expect(changed?.value).toBe("North Two");
    expect(changed?.rowVersion).not.toBe(own.rowVersion);
    fake.changeSettingElsewhere("sms.senderName", store, null);
    expect((await list(store)).find((v) => v.key === "sms.senderName")?.source).toBe("default");
  });
});

describe("fakeAdminServer: history (Task 9)", () => {
  type Row = Pick<AdminHistory, "what" | "action" | "actor" | "settingKey" | "rooftopId">;
  const history = async (headers: Record<string, string> = {}): Promise<Row[]> =>
    ((await call("GET", "/api/admin/history", { headers })).body as AdminHistory[]).map(({ what, action, actor, settingKey, rooftopId }) => ({
      what,
      action,
      actor,
      settingKey,
      rooftopId,
    }));
  const bodyOf = async () => (await call("GET", "/api/admin/history")).body as AdminHistory[];

  it("builds a made-up row with defaults, overridable", () => {
    expect(historyRow()).toEqual({
      at: fakeServerNow.toISOString(),
      action: "Update",
      entityType: "TenantSetting",
      actor: "Dana Example",
      what: "Setting",
      settingKey: "QuietHoursStart",
      rooftopId: null,
      person: null,
    });
    expect(historyRow({ what: "StaffView", action: "Ops:ImpersonationStart" })).toMatchObject({
      what: "StaffView",
      action: "Ops:ImpersonationStart",
      entityType: "ImpersonationSession",
      actor: "DealerDynamo staff",
      settingKey: null,
    });
  });

  it("answers newest first whatever order the rows were given in, keeping the given order for the same moment", async () => {
    const older = historyRow({ at: minutes(-60), actor: "Older" });
    const newer = historyRow({ at: minutes(-1), actor: "Newer" });
    const sameA = historyRow({ at: minutes(-30), actor: "Same A" });
    const sameB = historyRow({ at: minutes(-30), actor: "Same B" });
    withFake({ history: [older, sameA, sameB, newer] });
    expect((await bodyOf()).map((r) => r.actor)).toEqual(["Newer", "Same A", "Same B", "Older"]);
  });

  it("setHistory replaces the rows the next read sees", async () => {
    const fake = withFake({ history: [historyRow({ actor: "Before" })] });
    expect((await bodyOf()).map((r) => r.actor)).toEqual(["Before"]);
    fake.setHistory([historyRow({ actor: "After A" }), historyRow({ actor: "After B" })]);
    expect((await bodyOf()).map((r) => r.actor)).toEqual(["After A", "After B"]);
  });

  it("a dealer's setting set, change and clear add one row each, by the dealer's name; a same-value write adds none", async () => {
    withFake({ rooftops: [{ rooftopId: store, name: "Example Motors North" }], callerName: "Ada Example" });
    const first = await call("PUT", "/api/settings/sms.senderName", { body: { rooftopId: store, value: "Example One" } });
    const second = await call("PUT", "/api/settings/sms.senderName", { body: { rooftopId: store, value: "Example Two" }, headers: { "If-Match": first.etag ?? "" } });
    const same = await call("PUT", "/api/settings/sms.senderName", { body: { rooftopId: store, value: "Example Two" }, headers: { "If-Match": second.etag ?? "" } });
    expect(same.status).toBe(204);
    expect((await call("DELETE", `/api/settings/sms.senderName?rooftopId=${store}`, { headers: { "If-Match": same.etag ?? "" } })).status).toBe(204);
    const setting = { what: "Setting", settingKey: "sms.senderName", rooftopId: store, actor: "Ada Example" };
    expect(await history()).toEqual([
      { ...setting, action: "Delete" },
      { ...setting, action: "Update" },
      { ...setting, action: "Insert" },
    ]);
    // A refused write adds nothing.
    await call("PUT", "/api/settings/sms.senderName", { body: { rooftopId: store, value: "" } });
    expect(await history()).toHaveLength(3);
  });

  it("staff's setting change under a session adds a row by DealerDynamo staff", async () => {
    asOperator();
    expect((await call("PUT", "/api/settings/QuietHoursStart", { body: { value: "09:00" }, headers: viewing() })).status).toBe(204);
    expect(await history(viewing())).toEqual([{ what: "Setting", action: "Insert", settingKey: "QuietHoursStart", rooftopId: null, actor: "DealerDynamo staff" }]);
  });

  it("a key entry adds a connection row, accepted or refused, unless nothing changed; a collision adds none", async () => {
    const twilio = adminConnection(1, { rowVersion: "AAAAAAAAB9E=", rooftopId: store });
    const fake = withFake({ connections: [twilio], callerName: "Ada Example" });
    const put = (ifMatch: string) => call("PUT", `/api/admin/connections/${twilio.id}/secret`, { body: { credentials: { twilioAuthToken: "test-token-not-real-7890" } }, headers: { "If-Match": ifMatch } });
    const row = { what: "Connection", action: "Update", settingKey: null, rooftopId: store, actor: "Ada Example" };
    fake.refuseNextKeys("twilio-auth-failed");
    const refused = await put('"AAAAAAAAB9E="');
    expect(await history()).toEqual([row]);
    // The same refusal again changes nothing on the connection, so no row (the server's audit skips an unchanged row).
    fake.refuseNextKeys("twilio-auth-failed");
    const again = await put(refused.etag ?? "");
    expect(again.status).toBe(400);
    expect(await history()).toHaveLength(1);
    expect((await put(again.etag ?? "")).status).toBe(204);
    expect(await history()).toEqual([row, row]);
    const failed = adminConnection(2, { rowVersion: "AAAAAAAAB9G=", status: "AuthFailed" });
    const collider = withFake({ connections: [failed] });
    collider.nextKeysCollide();
    const collided = await call("PUT", `/api/admin/connections/${failed.id}/secret`, { body: { credentials: { twilioAuthToken: "test-token-not-real-7890" } }, headers: { "If-Match": '"AAAAAAAAB9G="' } });
    expect(collided.status).toBe(409);
    expect(await history()).toEqual([]);
  });

  it("starting and ending a session add staff view rows, also when another staff member ends it", async () => {
    const fake = asOperator();
    const base = `/ops/tenants/${tenantId}/impersonation`;
    const started = (await call("POST", base, { body: { reason: "Walk through the history page" } })).body as { sessionId: string };
    expect((await call("DELETE", `${base}/${started.sessionId}`)).status).toBe(204);
    // Ending an ended session again writes nothing.
    expect((await call("DELETE", `${base}/${started.sessionId}`)).status).toBe(204);
    fake.endSession(session);
    fake.endSession(session);
    const staffView = { what: "StaffView", settingKey: null, rooftopId: null, actor: "DealerDynamo staff" };
    expect((await call("GET", "/api/admin/history", { headers: viewing(fakeSessionId(1)) })).status).toBe(403);
    fake.setCaller("dealerAdmin");
    expect(await history()).toEqual([
      { ...staffView, action: "Ops:ImpersonationEnd" },
      { ...staffView, action: "Ops:ImpersonationEnd" },
      { ...staffView, action: "Ops:ImpersonationStart" },
    ]);
  });
});
