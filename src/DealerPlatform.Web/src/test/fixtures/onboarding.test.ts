import { describe, expect, it, vi } from "vitest";
import { problemResponse } from "../handlers";
import { server } from "../server";
import { connection, entitlement, fakeEntitlementId } from "./limits";
import { fakeOnboarding, type FakeOnboardingOptions, type StepRowFixture } from "./onboarding";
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
});
