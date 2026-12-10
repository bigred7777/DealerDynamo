import { describe, expect, it, vi } from "vitest";
import { problemResponse } from "../handlers";
import { server } from "../server";
import { connection, entitlement, fakeEntitlementId } from "./limits";
import { fakeOnboarding, fakeWebhookHost, type FakeOnboardingOptions, type StepRowFixture, type TwilioServiceFixture } from "./onboarding";
import { fakeServerNow } from "./tenants";

// The fake onboarding server must be no more permissive than the real one: later screens are tested against it.
const tenantId = "00000000-0000-4000-8000-000000000051";
const north = "00000000-0000-4000-9000-000000000001";
const rooftops = [{ id: north, name: "Example North Store" }];
const managed = connection("Sms", { config: { subaccountSid: "test-subaccount-1" } });
const brandDone = (upTo: string): StepRowFixture[] => {
  const order = ["business-profile", "brand", "campaign", "messaging-service", "carrier-optout"];
  return order.slice(0, order.indexOf(upTo) + 1).map((step) => ({ track: "SmsBrand", step, status: "Done", providerRef: `test-${step}` }));
};

function setUp(options: Partial<FakeOnboardingOptions> = {}) {
  const fake = fakeOnboarding(tenantId, { rooftops, ...options });
  server.use(...fake.handlers);
  return fake;
}

const configOf = (c: { config: unknown } | undefined) => (c?.config ?? {}) as Record<string, unknown>;
const url = (path: string) => new URL(`/ops/tenants/${tenantId}/onboarding${path}`, window.location.origin);
async function post(path: string, body: unknown, headers: Record<string, string> = {}) {
  const response = await fetch(url(path), { method: "POST", headers: { "Content-Type": "application/json", ...headers }, body: JSON.stringify(body) });
  return { status: response.status, body: (await response.json().catch(() => ({}))) as Record<string, unknown> };
}
async function read() {
  const response = await fetch(url(""));
  return { date: response.headers.get("Date"), body: (await response.json()) as { tracks: { track: string; units: { rooftopId: string | null; steps: { step: string; status: string; lastError: string | null }[] }[] }[] } };
}
async function stepOf(track: string, rooftopId: string | null, step: string) {
  const { body } = await read();
  return body.tracks.find((t) => t.track === track)?.units.find((u) => u.rooftopId === rooftopId)?.steps.find((s) => s.step === step);
}
const profile = {
  legalName: "Example Motors LLC",
  ein: "00-0000000",
  address: { street: "1 Example Way", city: "Exampleville", state: "NY", postalCode: "00000" },
  contact: { firstName: "Example", lastName: "Person", email: "person@example.com", phone: "+15550100001" },
};

describe("fakeOnboarding", () => {
  it("Answers_with_the_servers_Date_header", async () => {
    setUp();
    expect((await read()).date).toBe(fakeServerNow.toUTCString());
  });

  it("Runs_one_action_per_dealer_at_a_time", async () => {
    const fake = setUp({ profiles: [null], connections: [managed], rows: brandDone("business-profile") });
    const release = fake.holdActions();
    const first = post("/sms/brand", { rooftopId: null });
    await vi.waitFor(async () => {
      expect((await stepOf("SmsBrand", null, "brand"))?.status).toBe("InProgress");
    });
    const second = await post("/sms/subaccount", { rooftopId: null });
    expect(second).toMatchObject({ status: 409, body: { reasonCode: "provisioning-busy" } });
    // The mode and the store's brand unit are checked before the lock: those refusals come first.
    expect(await post("/sms/subaccount", { rooftopId: north })).toMatchObject({ status: 409, body: { reasonCode: "not-a-brand-unit" } });
    release();
    expect((await first).status).toBe(200);
    expect((await stepOf("SmsBrand", null, "brand"))?.status).toBe("WaitingOnProvider");
  });

  it("Reuses_a_stores_subaccount_only_with_its_id_and_secret", async () => {
    const fake = setUp({ connections: [connection("Sms", { config: {}, secretVersion: 0 })] });
    const answer = await post("/sms/subaccount", { rooftopId: null });
    expect(answer.status).toBe(200);
    expect(fake.connections()).toHaveLength(2);
  });

  it("Refuses_managed_actions_for_a_dealer_owned_channel", async () => {
    setUp({ entitlements: [entitlement({ id: fakeEntitlementId(1), key: "sms.dealerOwnedAccount", value: "true" })] });
    expect(await post("/sms/subaccount", { rooftopId: null })).toMatchObject({ status: 409, body: { reasonCode: "account-mode-dealer-owned" } });
  });

  it("A_stores_subaccount_needs_the_groups_unless_it_has_its_own", async () => {
    setUp({ profiles: [north] });
    expect(await post("/sms/subaccount", { rooftopId: north })).toMatchObject({ status: 409, body: { reasonCode: "subaccount-missing", blockingStep: "subaccount" } });
    server.resetHandlers();
    setUp({ profiles: [north], entitlements: [entitlement({ id: fakeEntitlementId(2), key: "sms.separateSubaccount", value: "true", rooftopId: north })] });
    expect((await post("/sms/subaccount", { rooftopId: north })).status).toBe(200);
  });

  it("Register_business_checks_the_type_the_saved_profile_and_its_version", async () => {
    setUp({ connections: [managed] });
    expect(await post("/sms/business-profile", { rooftopId: null, businessType: "Nonsense", address: null, contact: null })).toMatchObject({
      status: 400,
      body: { errors: { businessType: expect.any(String) as unknown } },
    });
    expect(await post("/sms/business-profile", { rooftopId: null, address: null, contact: null })).toMatchObject({
      status: 409,
      body: { reasonCode: "onboarding-profile-missing" },
    });
    // With the profile in the body: stored first, If-Match rules on the profile.
    expect((await post("/sms/business-profile", { rooftopId: null, ...profile })).status).toBe(200);
    server.resetHandlers();
    setUp({ connections: [managed], profiles: [null] });
    expect((await post("/sms/business-profile", { rooftopId: null, ...profile })).status).toBe(428);
    expect((await post("/sms/business-profile", { rooftopId: null, ...profile }, { "If-Match": '"stale"' })).status).toBe(412);
    server.resetHandlers();
    setUp({ connections: [managed], profiles: [null], rows: [{ track: "SmsBrand", step: "business-profile", status: "Done" }] });
    expect(await post("/sms/business-profile", { rooftopId: null, ...profile })).toMatchObject({
      status: 409,
      body: { reasonCode: "business-profile-approved", step: { step: "business-profile", status: "Done" } },
    });
    server.resetHandlers();
    setUp({ connections: [managed], profiles: [null], rows: [{ track: "SmsBrand", step: "business-profile", status: "WaitingOnProvider" }] });
    expect(await post("/sms/business-profile", { rooftopId: null, ...profile })).toMatchObject({ status: 409, body: { reasonCode: "business-profile-in-review" } });
    // Without a body, a waiting step answers the stored state.
    expect(await post("/sms/business-profile", { rooftopId: null, address: null, contact: null })).toMatchObject({ status: 200, body: { status: "WaitingOnProvider" } });
  });

  it("Campaign_needs_a_brand_unit_and_a_registered_brand", async () => {
    const campaign = { useCase: "MIXED", sampleMessages: ["Example Brand: your service is due soon.", "Example Brand: thanks for visiting us today."] };
    setUp({ connections: [managed] });
    expect(await post("/sms/campaign", { rooftopId: north, ...campaign })).toMatchObject({ status: 409, body: { reasonCode: "not-a-brand-unit" } });
    server.resetHandlers();
    setUp({ connections: [managed], entitlements: [entitlement({ id: fakeEntitlementId(3), key: "sms.campaignPerRooftop", value: "true" })] });
    expect(await post("/sms/campaign", { rooftopId: north, ...campaign })).toMatchObject({ status: 409, body: { reasonCode: "campaign-per-rooftop-not-supported" } });
    server.resetHandlers();
    setUp({ connections: [managed], rows: [{ track: "SmsBrand", step: "business-profile", status: "Done" }, { track: "SmsBrand", step: "brand", status: "Done" }] });
    expect(await post("/sms/campaign", { rooftopId: null, ...campaign })).toMatchObject({ status: 409, body: { reasonCode: "brand-not-registered" } });
  });

  it("Number_needs_the_brand_units_subaccount", async () => {
    setUp({ rows: brandDone("messaging-service") });
    expect(await post("/sms/number", { rooftopId: north })).toMatchObject({ status: 409, body: { reasonCode: "subaccount-missing" } });
  });

  it("Test_text_follows_consent_quiet_hours_and_a_live_stores_done_step", async () => {
    const ready: Partial<FakeOnboardingOptions> = {
      connections: [managed],
      rows: [...brandDone("carrier-optout"), { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done" }],
      optedInNumbers: ["+15550100002"],
      numbersWithoutConsent: ["+15550100003"],
    };
    setUp(ready);
    expect(await post("/sms/test-send", { rooftopId: north, to: "+15550100009" })).toMatchObject({ status: 409, body: { reasonCode: "test-send-no-customer" } });
    expect(await post("/sms/test-send", { rooftopId: north, to: "+15550100003" })).toMatchObject({ status: 409, body: { reasonCode: "sms-no-optin" } });
    server.resetHandlers();
    setUp({ ...ready, quietHours: true });
    expect(await post("/sms/test-send", { rooftopId: north, to: "+15550100002" })).toMatchObject({ status: 409, body: { reasonCode: "quiet-hours" } });
    server.resetHandlers();
    setUp({ ...ready, noSenderAddress: true });
    expect(await post("/sms/test-send", { rooftopId: north, to: "+15550100002" })).toMatchObject({ status: 409, body: { reasonCode: "no-sender-address" } });
    server.resetHandlers();
    setUp({
      ...ready,
      rows: [
        ...(ready.rows ?? []),
        { track: "SmsRooftop", rooftopId: north, step: "test-send", status: "Done" },
        { track: "SmsRooftop", rooftopId: north, step: "live", status: "Done" },
      ],
    });
    expect(await post("/sms/test-send", { rooftopId: north, to: "+15550100002" })).toMatchObject({ status: 200, body: { status: "Done", lastError: "test-send-pending" } });
  });

  it("A_test_text_again_on_a_store_that_is_not_live_waits_again", async () => {
    setUp({
      connections: [managed],
      rows: [
        ...brandDone("carrier-optout"),
        { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done" },
        { track: "SmsRooftop", rooftopId: north, step: "test-send", status: "Done" },
      ],
      optedInNumbers: ["+15550100002"],
    });
    expect(await post("/sms/test-send", { rooftopId: north, to: "+15550100002" })).toMatchObject({ status: 200, body: { status: "WaitingOnProvider", lastError: null } });
  });

  it("A_further_number_counts_against_the_stores_limit_and_leaves_the_step_as_it_is", async () => {
    const fake = setUp({
      connections: [managed],
      rows: [...brandDone("messaging-service"), { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done", providerRef: "test-number-a" }],
    });
    expect(await post("/sms/number", { rooftopId: north })).toMatchObject({ status: 409, body: { reasonCode: "numbers-per-rooftop-exceeded" } });
    server.resetHandlers();
    const more = setUp({
      connections: [managed],
      rows: [...brandDone("messaging-service"), { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done", providerRef: "test-number-a" }],
      entitlements: [entitlement({ id: fakeEntitlementId(4), key: "sms.numbersPerRooftop", value: "2" })],
    });
    expect((await post("/sms/number", { rooftopId: north })).status).toBe(200);
    expect(more.numbersOf(north)).toBe(2);
    expect(await stepOf("SmsRooftop", north, "number")).toMatchObject({ status: "Done" });
    expect(await post("/sms/number", { rooftopId: north })).toMatchObject({ status: 409, body: { reasonCode: "numbers-per-rooftop-exceeded" } });
    expect(fake.numbersOf(north)).toBe(1);
  });

  it("Refuses_control_characters_in_profile_fields_and_samples", async () => {
    setUp({ connections: [managed], rows: brandDone("brand") });
    const response = await fetch(url("/business-profile"), {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ ...profile, legalName: "Example\nMotors" }),
    });
    expect(response.status).toBe(400);
    expect(((await response.json()) as { errors: Record<string, string> }).errors).toHaveProperty("legalName");
    expect(
      await post("/sms/campaign", { rooftopId: null, useCase: "MIXED", sampleMessages: ["Example Brand: line one\nline two here", "Example Brand: thanks for visiting."] }),
    ).toMatchObject({ status: 400, body: { errors: { sampleMessages: expect.any(String) as unknown } } });
  });

  it("Saves_a_profile_for_another_operator_behind_the_page", async () => {
    const fake = setUp();
    fake.saveProfile(null);
    expect(await stepOf("SmsBrand", null, "business-profile")).toMatchObject({ status: "NotStarted" });
    const { body } = await read();
    expect((body.tracks[0]?.units[0]?.steps[0] as unknown as { hasProfile: boolean }).hasProfile).toBe(true);
  });

  it("Messaging_service_can_run_again_once_done", async () => {
    setUp({ connections: [managed], rows: brandDone("messaging-service") });
    expect(await post("/sms/messaging-service", { rooftopId: null })).toMatchObject({ status: 200, body: { status: "Done" } });
  });

  it("Step_endpoint_refuses_a_provider_id_on_a_provisioned_step_and_a_long_note", async () => {
    setUp();
    expect(await post("/sms-brand/brand", { status: "ActionRequired", reason: "Correction", providerRef: "x" })).toMatchObject({
      status: 400,
      body: { errors: { providerRef: expect.any(String) as unknown } },
    });
    expect(await post("/sms-brand/carrier-optout", { status: "InProgress", reason: "Checking", note: "n".repeat(501) })).toMatchObject({
      status: 400,
      body: { errors: { note: expect.any(String) as unknown } },
    });
  });

  it("An_override_records_the_state_the_server_would_record", async () => {
    const fake = setUp({ connections: [managed], profiles: [null], rows: brandDone("business-profile") });
    fake.answerWith("sms/brand", () => problemResponse(502, "provisioning-failed", "The provider call did not complete.", { reasonCode: "provider-outcome-unknown" }));
    expect((await post("/sms/brand", { rooftopId: null })).status).toBe(502);
    expect(await stepOf("SmsBrand", null, "brand")).toMatchObject({ status: "InProgress", lastError: "provider-outcome-unknown" });
    fake.answerWith("sms/brand", () => problemResponse(422, "provisioning-failed", "The provider refused the request.", { reasonCode: "twilio-21212" }));
    await post("/sms/brand", { rooftopId: null });
    expect(await stepOf("SmsBrand", null, "brand")).toMatchObject({ status: "ActionRequired", lastError: "twilio-21212" });
  });

  // ---- bring-your-own Twilio (Task 14) ----

  describe("bring-your-own", () => {
    const ownLimit = entitlement({ id: fakeEntitlementId(9), key: "sms.dealerOwnedAccount", value: "true" });
    const sid = "TestAccount0001";
    const service = (overrides: Partial<TwilioServiceFixture> = {}): TwilioServiceFixture => ({
      sid: "TestService0001",
      friendlyName: "Example texting",
      campaignStatus: "VERIFIED",
      numbers: [
        { sid: "TestNumber0001", e164: "+15550100001" },
        { sid: "TestNumber0002", e164: "+15550100002" },
      ],
      inboundHost: null,
      statusHost: null,
      ...overrides,
    });
    const verified = (overrides: Parameters<typeof connection>[1] = {}) =>
      connection("Sms", { ownership: "Dealer", status: "Active", secretVersion: 1, config: { accountSid: sid, verifiedAccountRef: sid }, ...overrides });
    const ops = (path: string) => new URL(`/ops/tenants/${tenantId}/${path}`, window.location.origin);
    async function send(method: string, path: string, body: unknown, headers: Record<string, string> = {}) {
      const response = await fetch(ops(path), { method, headers: { "Content-Type": "application/json", ...headers }, body: JSON.stringify(body) });
      return { status: response.status, etag: response.headers.get("ETag"), body: (await response.json().catch(() => ({}))) as Record<string, unknown> };
    }
    const list = async (query = "") => {
      const response = await fetch(url(`/sms/adoption${query}`));
      return { status: response.status, body: (await response.json()) as Record<string, unknown> };
    };

    it("Creating_a_connection_checks_the_shape_the_mode_and_answers_a_draft_with_its_one_time_key", async () => {
      const fake = setUp({ entitlements: [ownLimit] });
      const body = { provider: "Twilio", channel: "Sms", ownership: "Dealer", config: { accountSid: "not-a-sid!" } };
      expect(await send("POST", "connections", body)).toMatchObject({ status: 400, body: { errors: { "config.accountSid": expect.any(String) as unknown } } });
      expect(await send("POST", "connections", { ...body, config: { accountSid: sid, authToken: "x" } })).toMatchObject({ status: 400, body: { errors: { config: expect.any(String) as unknown } } });
      expect(await send("POST", "connections", { ...body, ownership: "Platform", config: {} })).toMatchObject({ status: 409, body: { reasonCode: "account-mode-mismatch" } });
      const created = await send("POST", "connections", { ...body, config: { accountSid: sid, providerHandlesStopReply: true } });
      expect(created).toMatchObject({ status: 201, body: { status: "Draft", secretVersion: 0, ownership: "Dealer", providerHandlesStopReply: true, webhookRouteKey: expect.any(String) as unknown } });
      expect(created.etag).toMatch(/^"/);
      // The key is in that answer only, not in the list.
      expect(JSON.stringify(fake.connections())).not.toContain("webhookRouteKey");
    });

    it("Keys_are_checked_a_refusal_records_itself_and_carries_the_new_etag", async () => {
      const draft = connection("Sms", { ownership: "Dealer", status: "Draft", secretVersion: 0, config: { accountSid: sid } });
      const fake = setUp({ entitlements: [ownLimit], connections: [draft], twilioAccounts: { [sid]: { authToken: "not-a-real-token" } } });
      const path = `connections/${draft.id}/secret`;
      const etag = `"${draft.rowVersion}"`;
      expect((await send("PUT", path, { credentials: { twilioAuthToken: "not-a-real-token" } })).status).toBe(428);
      expect(await send("PUT", path, { credentials: { twilioApiKeySid: "test-key-1" } }, { "If-Match": etag })).toMatchObject({
        status: 400,
        body: { errors: { "credentials.twilioAuthToken": expect.any(String) as unknown } },
      });
      const refused = await send("PUT", path, { credentials: { twilioAuthToken: "also-not-a-real-token" } }, { "If-Match": etag });
      expect(refused).toMatchObject({ status: 400, body: { errors: { credentials: "twilio-auth-failed" } } });
      expect(refused.etag).not.toBe(etag);
      expect(fake.connections()[0]).toMatchObject({ secretVersion: 0, lastError: "twilio-auth-failed" });
      // The old version is stale now; the refusal's works.
      expect((await send("PUT", path, { credentials: { twilioAuthToken: "not-a-real-token" } }, { "If-Match": etag })).status).toBe(412);
      const saved = await send("PUT", path, { credentials: { twilioAuthToken: "not-a-real-token" } }, { "If-Match": refused.etag ?? "" });
      expect(saved.status).toBe(204);
      expect(fake.connections()[0]).toMatchObject({ secretVersion: 1, secretHint: "oken", lastError: null, config: { accountSid: sid, verifiedAccountRef: sid } });
      fake.refuseNextKeys("account-changed");
      const changed = await send("PUT", path, { credentials: { twilioAuthToken: "not-a-real-token" } }, { "If-Match": saved.etag ?? "" });
      expect(changed).toMatchObject({ status: 409, body: { reasonCode: "account-changed" } });
      expect(changed.etag).not.toBe(saved.etag);
    });

    it("New_keys_switch_an_auth_failed_connection_back_on", async () => {
      const failed = verified({ status: "AuthFailed", lastError: "twilio-auth-failed" });
      const fake = setUp({ entitlements: [ownLimit], connections: [failed], twilioAccounts: { [sid]: { authToken: "not-a-real-token" } } });
      expect((await send("PUT", `connections/${failed.id}/secret`, { credentials: { twilioAuthToken: "not-a-real-token" } }, { "If-Match": `"${failed.rowVersion}"` })).status).toBe(204);
      expect(fake.connections()[0]?.status).toBe("Active");
    });

    it("Switching_on_needs_a_reason_a_version_and_keys", async () => {
      const draft = connection("Sms", { ownership: "Dealer", status: "Draft", secretVersion: 0, config: { accountSid: sid } });
      const fake = setUp({ entitlements: [ownLimit], connections: [draft] });
      const path = `connections/${draft.id}/status`;
      expect(await send("POST", path, { status: "Active" }, { "If-Match": `"${draft.rowVersion}"` })).toMatchObject({ status: 400, body: { errors: { reason: expect.any(String) as unknown } } });
      expect((await send("POST", path, { status: "Active", reason: "Keys accepted" })).status).toBe(428);
      expect(await send("POST", path, { status: "Active", reason: "Keys accepted" }, { "If-Match": `"${draft.rowVersion}"` })).toMatchObject({ status: 400, body: { errors: { status: expect.any(String) as unknown } } });
      const disabled = await send("POST", path, { status: "Disabled", reason: "Wrong Account SID" }, { "If-Match": `"${draft.rowVersion}"` });
      expect(disabled.status).toBe(204);
      expect(fake.connections()[0]?.status).toBe("Disabled");
    });

    it("The_stop_reply_setting_needs_a_value_a_reason_and_is_refused_on_a_disabled_connection", async () => {
      const active = verified();
      const fake = setUp({ entitlements: [ownLimit], connections: [active, verified({ id: "00000000-0000-4000-8000-0000000c0009", status: "Disabled" })] });
      const path = `connections/${active.id}/stop-reply`;
      const etag = `"${active.rowVersion}"`;
      expect(await send("POST", path, { reason: "Twilio replies on" }, { "If-Match": etag })).toMatchObject({ status: 400, body: { errors: { providerHandlesStopReply: expect.any(String) as unknown } } });
      expect(await send("POST", path, { providerHandlesStopReply: true }, { "If-Match": etag })).toMatchObject({ status: 400, body: { errors: { reason: expect.any(String) as unknown } } });
      const changed = await send("POST", path, { providerHandlesStopReply: true, reason: "Twilio replies on" }, { "If-Match": etag });
      expect(changed.status).toBe(204);
      expect(fake.connections()[0]?.providerHandlesStopReply).toBe(true);
      // Unchanged: the same version back.
      expect((await send("POST", path, { providerHandlesStopReply: true, reason: "Again" }, { "If-Match": changed.etag ?? "" })).etag).toBe(changed.etag);
      expect((await send("POST", path, { providerHandlesStopReply: false, reason: "Old version" }, { "If-Match": etag })).status).toBe(412);
      const off = fake.connections()[1];
      expect(await send("POST", `connections/${off?.id ?? ""}/stop-reply`, { providerHandlesStopReply: true, reason: "Off" }, { "If-Match": `"${off?.rowVersion ?? ""}"` })).toMatchObject({
        status: 409,
        body: { reasonCode: "connection-disabled" },
      });
    });

    it("The_adoption_list_needs_the_dealers_verified_connection_and_says_which_store_uses_a_number", async () => {
      setUp({ entitlements: [ownLimit] });
      expect(await list()).toMatchObject({ status: 409, body: { reasonCode: "dealer-connection-missing" } });
      server.resetHandlers();
      setUp({ entitlements: [ownLimit], connections: [verified({ config: { accountSid: sid } })], twilioAccounts: { [sid]: { authToken: "not-a-real-token" } } });
      expect(await list()).toMatchObject({ status: 409, body: { reasonCode: "dealer-keys-not-verified" } });
      server.resetHandlers();
      const fake = setUp({ entitlements: [ownLimit], connections: [verified()], twilioAccounts: { [sid]: { authToken: "not-a-real-token", services: [service({ inboundHost: "crm.example.com" })], truncated: true } } });
      expect(await list()).toMatchObject({
        status: 200,
        body: { truncated: true, services: [{ sid: "TestService0001", campaignStatus: "VERIFIED", inboundRequestHost: "crm.example.com", inboundIsOurs: false, adopted: false }] },
      });
      expect((await post("/sms/adopt-service", { messagingServiceSid: "TestService0001", replaceWebhooks: true })).status).toBe(200);
      expect((await post("/sms/adopt-number", { rooftopId: north, phoneNumberSid: "TestNumber0002" })).status).toBe(200);
      const after = (await list()).body as { services: { adopted: boolean; numbers: { sid: string; assignedRooftopId: string | null }[] }[] };
      expect(after.services[0]?.adopted).toBe(true);
      expect(after.services[0]?.numbers).toEqual([
        { sid: "TestNumber0001", e164: "+15550100001", assignedRooftopId: null },
        { sid: "TestNumber0002", e164: "+15550100002", assignedRooftopId: north },
      ]);
      fake.twilioRejectsKeys();
      expect(await list()).toMatchObject({ status: 502, body: { reasonCode: "twilio-auth-failed" } });
      expect(fake.connections()[0]?.status).toBe("AuthFailed");
    });

    it.each<[string, Partial<TwilioServiceFixture>]>([
      ["campaign-not-approved", { campaignStatus: "FAILED" }],
      ["no-numbers", { numbers: [] }],
      ["inbound-webhook-on-number", { useInboundWebhookOnNumber: true }],
      ["inbound-method-not-post", { inboundMethod: "GET" }],
    ])("Adopting_refuses_%s_and_changes_nothing", async (code, overrides) => {
      const fake = setUp({ entitlements: [ownLimit], connections: [verified()], twilioAccounts: { [sid]: { authToken: "not-a-real-token", services: [service(overrides)] } } });
      expect(await post("/sms/adopt-service", { messagingServiceSid: "TestService0001", replaceWebhooks: false })).toMatchObject({ status: 409, body: { reasonCode: code } });
      expect((await stepOf("SmsBrand", null, "messaging-service"))?.status).toBe("NotStarted");
      expect(configOf(fake.connections()[0])).not.toHaveProperty("messagingServiceSid");
    });

    it("Adopting_checks_in_the_servers_order", async () => {
      // Field first, then the mode, then managed progress, then the connection.
      setUp({ entitlements: [ownLimit], rows: [{ track: "SmsBrand", step: "messaging-service", status: "Done" }] });
      expect(await post("/sms/adopt-service", { replaceWebhooks: false })).toMatchObject({ status: 400, body: { errors: { messagingServiceSid: expect.any(String) as unknown } } });
      expect(await post("/sms/adopt-service", { messagingServiceSid: "TestService0001" })).toMatchObject({ status: 409, body: { reasonCode: "mode-switch-not-supported" } });
      server.resetHandlers();
      setUp({ connections: [managed] });
      expect(await post("/sms/adopt-service", { messagingServiceSid: "TestService0001" })).toMatchObject({ status: 409, body: { reasonCode: "not-dealer-owned" } });
      server.resetHandlers();
      setUp({ entitlements: [ownLimit], connections: [verified({ config: { accountSid: sid, verifiedAccountRef: sid, messagingServiceSid: "TestService0009" } })], twilioAccounts: { [sid]: { authToken: "not-a-real-token", services: [service()] } } });
      expect(await post("/sms/adopt-service", { messagingServiceSid: "TestService0001" })).toMatchObject({ status: 409, body: { reasonCode: "service-already-adopted" } });
    });

    it("Adopting_asks_consent_before_replacing_hosts_and_marks_the_brand_steps_done", async () => {
      const own = service({ inboundHost: fakeWebhookHost, statusHost: fakeWebhookHost, inboundOf: "another", statusOf: "another" });
      const fake = setUp({ entitlements: [ownLimit], connections: [verified()], twilioAccounts: { [sid]: { authToken: "not-a-real-token", services: [own] } } });
      expect(await post("/sms/adopt-service", { messagingServiceSid: "TestService0001", replaceWebhooks: false })).toMatchObject({
        status: 409,
        body: { reasonCode: "webhooks-would-be-replaced", detail: expect.stringContaining(fakeWebhookHost) as unknown },
      });
      expect((await post("/sms/adopt-service", { messagingServiceSid: "TestService0001", replaceWebhooks: true })).status).toBe(200);
      for (const step of ["business-profile", "brand", "campaign", "messaging-service"]) expect((await stepOf("SmsBrand", null, step))?.status).toBe("Done");
      expect(configOf(fake.connections()[0])).toMatchObject({ messagingServiceSid: "TestService0001" });
      // Again: nothing to replace, nothing changes.
      expect((await post("/sms/adopt-service", { messagingServiceSid: "TestService0001", replaceWebhooks: false })).status).toBe(200);
    });

    it("A_held_adoption_list_is_recorded_and_answers_once_released", async () => {
      const fake = setUp({ entitlements: [ownLimit], connections: [verified()], twilioAccounts: { [sid]: { authToken: "not-a-real-token", services: [service()] } } });
      const release = fake.holdAdoptionList();
      const pending = list();
      // Released before it is awaited (no waiting in tests): it answers normally and was recorded once. That it waits while held is shown
      // by the page test A_press_during_the_re_read_sends_nothing.
      release();
      expect((await pending).status).toBe(200);
      expect(fake.requests.filter((r) => r.path === "sms/adoption")).toHaveLength(1);
    });

    it("A_verified_campaign_without_a_sid_is_refused", async () => {
      setUp({ entitlements: [ownLimit], connections: [verified()], twilioAccounts: { [sid]: { authToken: "not-a-real-token", services: [service({ campaignSid: null })] } } });
      expect(await post("/sms/adopt-service", { messagingServiceSid: "TestService0001" })).toMatchObject({ status: 409, body: { reasonCode: "campaign-not-approved" } });
    });

    it("Consent_is_asked_per_address_when_only_one_is_another_connections", async () => {
      const mixed = service({ inboundHost: fakeWebhookHost, statusHost: fakeWebhookHost, statusOf: "another" });
      setUp({ entitlements: [ownLimit], connections: [verified()], twilioAccounts: { [sid]: { authToken: "not-a-real-token", services: [mixed] } } });
      expect(await post("/sms/adopt-service", { messagingServiceSid: "TestService0001", replaceWebhooks: false })).toMatchObject({
        status: 409,
        body: { reasonCode: "webhooks-would-be-replaced" },
      });
      expect((await post("/sms/adopt-service", { messagingServiceSid: "TestService0001", replaceWebhooks: true })).status).toBe(200);
    });

    it("A_number_the_store_holds_on_another_connection_is_refused", async () => {
      const fake = setUp({ entitlements: [ownLimit], connections: [verified()], twilioAccounts: { [sid]: { authToken: "not-a-real-token", services: [service()] } } });
      await post("/sms/adopt-service", { messagingServiceSid: "TestService0001" });
      fake.assignNumber("+15550100001", north, "00000000-0000-4000-8000-0000000c0099");
      expect(await post("/sms/adopt-number", { rooftopId: north, phoneNumberSid: "TestNumber0001" })).toMatchObject({ status: 409, body: { reasonCode: "number-assigned-to-another-rooftop" } });
    });

    it("The_stores_number_limit_wins_over_the_groups", async () => {
      const limits = [
        ownLimit,
        entitlement({ id: fakeEntitlementId(10), key: "sms.numbersPerRooftop", value: "1" }),
        entitlement({ id: fakeEntitlementId(11), key: "sms.numbersPerRooftop", value: "2", rooftopId: north }),
      ];
      setUp({ entitlements: limits, connections: [verified()], twilioAccounts: { [sid]: { authToken: "not-a-real-token", services: [service()] } } });
      await post("/sms/adopt-service", { messagingServiceSid: "TestService0001" });
      expect((await post("/sms/adopt-number", { rooftopId: north, phoneNumberSid: "TestNumber0001" })).status).toBe(200);
      expect((await post("/sms/adopt-number", { rooftopId: north, phoneNumberSid: "TestNumber0002" })).status).toBe(200);
    });

    it.each(["Draft", "AuthFailed"] as const)("A_test_text_is_queued_whatever_the_%s_connection_as_the_server_queues_it", async (status) => {
      // The server's queue checks the customer, consent, quiet hours and the store's inbound address, not the connection: a Draft or
      // AuthFailed connection's test text is queued (200) and blocked later at sending, so the step fails by the reconciler.
      setUp({
        entitlements: [ownLimit],
        connections: [verified({ status })],
        optedInNumbers: ["+15550100099"],
        rows: [...brandDone("carrier-optout"), { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done" }],
      });
      expect(await post("/sms/test-send", { rooftopId: north, to: "+15550100099" })).toMatchObject({ status: 200, body: { status: "WaitingOnProvider" } });
    });

    it("A_number_needs_the_adopted_service_and_is_one_stores_only", async () => {
      setUp({ entitlements: [ownLimit], connections: [verified()], twilioAccounts: { [sid]: { authToken: "not-a-real-token", services: [service()] } } });
      expect(await post("/sms/adopt-number", { rooftopId: north, phoneNumberSid: "TestNumber0001" })).toMatchObject({ status: 409, body: { blockingStep: "messaging-service" } });
      await post("/sms/adopt-service", { messagingServiceSid: "TestService0001" });
      expect(await post("/sms/adopt-number", { rooftopId: north, phoneNumberSid: "TestNumber0009" })).toMatchObject({ status: 409, body: { reasonCode: "number-not-in-service" } });
      expect(await post("/sms/adopt-number", { rooftopId: north, phoneNumberSid: "TestNumber0001" })).toMatchObject({ status: 200, body: { number: "+15550100001" } });
      expect(await post("/sms/adopt-number", { rooftopId: north, phoneNumberSid: "TestNumber0002" })).toMatchObject({ status: 409, body: { reasonCode: "numbers-per-rooftop-exceeded" } });
      expect((await stepOf("SmsRooftop", north, "number"))?.status).toBe("Done");
    });
  });
});
