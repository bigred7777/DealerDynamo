import { describe, expect, it } from "vitest";
import { connection, entitlement, fakeEntitlementId } from "../../test/fixtures/limits";
import { fakeOnboarding } from "../../test/fixtures/onboarding";
import { brandUnitOf, channelIncluded, isDealerOwned, stepKey, storeBrandUnits, trackSegment, unitKey, wizardSteps } from "./onboardingModel";
import { findStep, onboardingTabs } from "./stepCatalog";

const tenantId = "00000000-0000-4000-8000-000000000031";
const north = "00000000-0000-4000-9000-000000000001";
const south = "00000000-0000-4000-9000-000000000002";
const rooftops = [
  { id: north, name: "Example North Store" },
  { id: south, name: "Example South Store" },
];
const now = new Date("2026-12-10T15:00:00Z");

describe("onboardingModel", () => {
  it("Wizard_steps_combine_the_profile_the_connection_and_the_server_steps", () => {
    const fake = fakeOnboarding(tenantId, {
      rooftops,
      profiles: [null],
      connections: [connection("Sms")],
      rows: [
        { track: "SmsBrand", step: "business-profile", status: "Done" },
        { track: "SmsBrand", step: "brand", status: "WaitingOnProvider" },
      ],
    });
    const steps = wizardSteps(fake.overview().tracks, fake.connections(), "SmsBrand", null, now, "managed");
    expect(steps.map((s) => [s.definition.id, s.status.words])).toEqual([
      ["business-details", "Done"],
      ["subaccount", "Done"],
      ["business-profile", "Done"],
      ["brand", "Waiting"],
      ["campaign", "Not started"],
      ["messaging-service", "Not started"],
      ["carrier-optout", "Not started"],
    ]);
    // A unit the server does not list: every step Not started.
    expect(wizardSteps(fake.overview().tracks, [], "SmsBrand", south, now, "managed").every((s) => s.status.state === "notStarted")).toBe(true);
    // Bring-your-own: the dealer's own account, its keys, the service that stands for the registration steps, and the opt-out.
    expect(wizardSteps(fake.overview().tracks, [], "SmsBrand", null, now, "dealerOwned").map((s) => s.definition.id)).toEqual([
      "own-account",
      "own-keys",
      "own-service",
      "carrier-optout",
    ]);
    expect(wizardSteps(fake.overview().tracks, [], "SmsRooftop", north, now, "dealerOwned").map((s) => s.definition.id)).toEqual(["own-number", "test-send", "live"]);
  });

  it("Bring_your_own_account_and_keys_read_the_dealers_connection", () => {
    const fake = fakeOnboarding(tenantId, { rooftops });
    const dealer = (overrides: Parameters<typeof connection>[1]) => connection("Sms", { ownership: "Dealer", config: { accountSid: "TestAccount0001" }, ...overrides });
    const words = (connections: ReturnType<typeof connection>[]) =>
      wizardSteps(fake.overview().tracks, connections, "SmsBrand", null, now, "dealerOwned").slice(0, 2).map((s) => s.status.words);
    expect(words([])).toEqual(["Not started", "Not started"]);
    // A managed connection is not the dealer's account.
    expect(words([connection("Sms")])).toEqual(["Not started", "Not started"]);
    expect(words([dealer({ status: "Draft", secretVersion: 0 })])).toEqual(["Done", "Not started"]);
    const verified = { accountSid: "TestAccount0001", verifiedAccountRef: "TestAccount0001" };
    expect(words([dealer({ status: "Draft", secretVersion: 1, config: verified })])).toEqual(["Done", "In progress"]);
    expect(words([dealer({ status: "Active", secretVersion: 1, config: verified })])).toEqual(["Done", "Done"]);
    // Keys stored for another account than the connection's do not count.
    expect(words([dealer({ status: "Active", secretVersion: 1, config: { accountSid: "TestAccount0001", verifiedAccountRef: "TestAccount0002" } })])).toEqual(["Done", "Not started"]);
    expect(words([dealer({ status: "AuthFailed", secretVersion: 1, config: verified, lastError: "twilio-auth-failed" })])).toEqual(["Done", "Needs attention"]);
    // A switched-off connection is not the account any more.
    expect(words([dealer({ status: "Disabled", secretVersion: 0 })])).toEqual(["Not started", "Not started"]);
  });

  it("Bring_your_own_email_account_and_keys_read_the_dealers_sendgrid_connection", () => {
    const fake = fakeOnboarding(tenantId, { rooftops });
    const dealer = (overrides: Parameters<typeof connection>[1]) => connection("Email", { ownership: "Dealer", config: { region: "Global" }, ...overrides });
    const words = (connections: ReturnType<typeof connection>[]) =>
      wizardSteps(fake.overview().tracks, connections, "EmailGroup", null, now, "dealerOwned").slice(0, 2).map((s) => s.status.words);
    expect(words([])).toEqual(["Not started", "Not started"]);
    // A texting connection or a managed email connection is not the dealer's SendGrid account.
    expect(words([connection("Sms", { ownership: "Dealer", config: { accountSid: "TestAccount0001" } }), connection("Email")])).toEqual(["Not started", "Not started"]);
    expect(words([dealer({ status: "Draft", secretVersion: 0 })])).toEqual(["Done", "Not started"]);
    // SendGrid names the account only when it accepts a key (its id), so a recorded account is what counts.
    const verified = { region: "Global", verifiedAccountRef: "1000001" };
    expect(words([dealer({ status: "Draft", secretVersion: 1, config: { region: "Global" } })])).toEqual(["Done", "Not started"]);
    expect(words([dealer({ status: "Draft", secretVersion: 1, config: verified })])).toEqual(["Done", "In progress"]);
    expect(words([dealer({ status: "Draft", secretVersion: 1, config: verified, lastError: "sendgrid-auth-failed" })])).toEqual(["Done", "Needs attention"]);
    expect(words([dealer({ status: "Active", secretVersion: 1, config: verified })])).toEqual(["Done", "Done"]);
    const failed = wizardSteps(fake.overview().tracks, [dealer({ status: "AuthFailed", secretVersion: 1, config: verified, lastError: null })], "EmailGroup", null, now, "dealerOwned")[1];
    expect(failed?.status.code).toBe("sendgrid-auth-failed");
  });

  it("Email_connect_reads_managed_era_progress_on_the_sendgrid_account_step", () => {
    const managedEra = fakeOnboarding(tenantId, { rooftops, rows: [{ track: "EmailGroup", step: "subuser", status: "Done" }] });
    const connect = wizardSteps(managedEra.overview().tracks, [], "EmailGroup", null, now, "dealerOwned").find((s) => s.definition.id === "own-connect");
    expect(connect?.status).toMatchObject({ state: "needsAttention", code: "mode-switch-not-supported" });
    const adopted = fakeOnboarding(tenantId, { rooftops, rows: [{ track: "EmailGroup", step: "subuser", status: "Done", adopted: true }] });
    expect(wizardSteps(adopted.overview().tracks, [], "EmailGroup", null, now, "dealerOwned").find((s) => s.definition.id === "own-connect")?.status.state).toBe("notStarted");
    expect(findStep(onboardingTabs.email, "subdomain", "dealerOwned")?.id).toBe("own-connect");
    expect(findStep(onboardingTabs.email, "subuser", "dealerOwned")?.id).toBe("own-connect");
    expect(findStep(onboardingTabs.email, "subdomain")?.id).toBe("subdomain");
  });

  it("A_server_step_name_finds_the_step_of_the_mode", () => {
    expect(findStep(onboardingTabs.texting, "messaging-service")?.id).toBe("messaging-service");
    expect(findStep(onboardingTabs.texting, "messaging-service", "dealerOwned")?.id).toBe("own-service");
    // The steps the adoption completes together name "Choose messaging service" in bring-your-own mode.
    for (const name of ["business-profile", "brand", "campaign"]) expect(findStep(onboardingTabs.texting, name, "dealerOwned")?.id).toBe("own-service");
    expect(findStep(onboardingTabs.texting, "number", "dealerOwned")?.id).toBe("own-number");
    expect(findStep(onboardingTabs.texting, "carrier-optout", "dealerOwned")?.id).toBe("carrier-optout");
  });

  it("A_store_texts_under_its_own_brand_only_once_its_registration_is_done", () => {
    const fake = fakeOnboarding(tenantId, { rooftops, profiles: [north] });
    expect(storeBrandUnits(fake.overview().tracks)).toEqual([north]);
    expect(brandUnitOf(fake.overview().tracks, north)).toBeNull();
    fake.setStep({ track: "SmsBrand", rooftopId: north, step: "business-profile", status: "Done" });
    expect(brandUnitOf(fake.overview().tracks, north)).toBe(north);
    expect(brandUnitOf(fake.overview().tracks, south)).toBeNull();
  });

  it("Dealer_owned_follows_the_connections_else_the_contract_limit", () => {
    const limit = [entitlement({ id: fakeEntitlementId(1), key: "sms.dealerOwnedAccount", value: "true" })];
    expect(isDealerOwned("Sms", [], [], now)).toBe(false);
    expect(isDealerOwned("Sms", [], limit, now)).toBe(true);
    // A managed connection decides, whatever the limit says.
    expect(isDealerOwned("Sms", [connection("Sms")], limit, now)).toBe(false);
    expect(isDealerOwned("Sms", [connection("Sms", { ownership: "Dealer" })], [], now)).toBe(true);
    // A switched-off connection does not count; another channel's neither.
    expect(isDealerOwned("Sms", [connection("Sms", { status: "Disabled" })], limit, now)).toBe(true);
    expect(isDealerOwned("Email", [connection("Sms", { ownership: "Dealer" })], [], now)).toBe(false);
  });

  it("Texting_is_in_the_contract_for_the_group_or_one_store", () => {
    const storeOnly = [entitlement({ id: fakeEntitlementId(2), key: "sms.included", value: "true", rooftopId: north })];
    expect(channelIncluded("Sms", [], null, now)).toBe(false);
    expect(channelIncluded("Sms", storeOnly, null, now)).toBe(false);
    expect(channelIncluded("Sms", storeOnly, north, now)).toBe(true);
    expect(channelIncluded("Sms", storeOnly, south, now)).toBe(false);
  });

  it("Unit_and_step_keys_name_the_track_unit_and_step", () => {
    expect(unitKey("SmsBrand", null)).toBe("SmsBrand:group");
    expect(stepKey("SmsRooftop", north, "number")).toBe(`SmsRooftop:${north}/number`);
  });

  it("Track_segments_are_kebab_case", () => {
    expect(trackSegment("SmsBrand")).toBe("sms-brand");
    expect(trackSegment("EmailRooftopDomain")).toBe("email-rooftop-domain");
  });
});
