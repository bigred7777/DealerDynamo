import { describe, expect, it } from "vitest";
import { connection, entitlement, fakeEntitlementId } from "../../test/fixtures/limits";
import { fakeOnboarding } from "../../test/fixtures/onboarding";
import { brandUnitOf, channelIncluded, isDealerOwned, stepKey, storeBrandUnits, trackSegment, unitKey, wizardSteps } from "./onboardingModel";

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
    // Bring-your-own: no business details and no DealerDynamo Twilio account; the server's steps stay.
    expect(wizardSteps(fake.overview().tracks, [], "SmsBrand", null, now, "dealerOwned").map((s) => s.definition.id)).toEqual([
      "business-profile",
      "brand",
      "campaign",
      "messaging-service",
      "carrier-optout",
    ]);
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
