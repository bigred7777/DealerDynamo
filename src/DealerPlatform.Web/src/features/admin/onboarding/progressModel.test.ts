import { describe, expect, it } from "vitest";
import { adminOnboarding, type OnboardingRowFixture } from "../../../test/fixtures/admin";
import { fakeRooftopId } from "../../../test/fixtures/tenants";
import { wordsForServerStatus } from "../../onboarding/onboardingStatus";
import { buildProgress, statusText, statusWords, type ProgressInput } from "./progressModel";

const north = { rooftopId: fakeRooftopId(1), name: "Example Motors North" };
const south = { rooftopId: fakeRooftopId(2), name: "Example Motors South" };
const now = new Date("2026-12-10T15:00:00Z");
const included = (key: string, value: string, rooftopId: string | null = null) => ({
  key,
  value,
  rooftopId,
  effectiveFrom: "2026-01-01T00:00:00Z",
  effectiveTo: null,
});
const bothIncluded = [included("sms.included", "true"), included("email.included", "true")];

function input(overrides: Partial<ProgressInput> & { rows?: OnboardingRowFixture[] } = {}): ProgressInput {
  const rooftops = overrides.rooftops ?? [north, south];
  return {
    onboarding: overrides.onboarding ?? adminOnboarding(rooftops, overrides.rows),
    rooftops,
    channels: overrides.channels ?? [
      { channel: "Sms", accountMode: "Managed", live: false },
      { channel: "Email", accountMode: "Managed", live: false },
    ],
    entitlements: "entitlements" in overrides ? overrides.entitlements : bothIncluded,
    now,
  };
}

const stepNames = (unit: { groups: { steps: { name: string }[] }[] } | undefined) => unit?.groups.flatMap((g) => g.steps.map((s) => s.name));

describe("progressModel", () => {
  it("Status_words_are_the_staff_words", () => {
    for (const [status, words] of Object.entries(statusWords)) expect(words).toBe(wordsForServerStatus(status));
    expect(Object.keys(statusWords)).toHaveLength(6);
    expect(statusText("SomethingNew")).toBe("SomethingNew");
  });

  it("Groups_the_texting_steps_group_first_then_each_store_by_the_overviews_order", () => {
    const progress = buildProgress(input({ rooftops: [north, south] }));
    const texting = progress.channels[0];
    expect(texting?.name).toBe("Texting");
    expect(texting?.units.map((u) => u.name)).toEqual(["Your dealership", "Example Motors North", "Example Motors South"]);
    expect(stepNames(texting?.units[0])).toEqual([
      "Business registration with Twilio",
      "Brand registration with the carriers",
      "Texting campaign approval",
      "Texting connected to DealerDynamo",
      "STOP replies checked",
    ]);
    expect(stepNames(texting?.units[1])).toEqual(["Phone number for the store", "Test text", "Texting live at this store"]);
  });

  it("Puts_a_stores_own_registration_under_that_store_before_its_texting_steps", () => {
    const progress = buildProgress(input({ rows: [{ track: "SmsBrand", rooftopId: south.rooftopId, step: "business-profile", status: "Done" }] }));
    const store = progress.channels[0]?.units.find((u) => u.name === south.name);
    expect(store?.groups.map((g) => g.heading)).toEqual(["Registered under this store's own tax ID", "Texting at this store"]);
    expect(store?.groups[0]?.steps[0]).toMatchObject({ name: "Business registration with Twilio", status: "Done" });
  });

  it("Leaves_out_the_steps_stood_for_in_dealer_owned_mode_and_shows_their_messages_under_the_standing_step", () => {
    const progress = buildProgress(
      input({
        channels: [
          { channel: "Sms", accountMode: "DealerOwned", live: true },
          { channel: "Email", accountMode: "DealerOwned", live: false },
        ],
        rows: [
          { track: "SmsBrand", rooftopId: null, step: "campaign", status: "Done", lastError: "campaign-not-approved", adopted: true },
          { track: "SmsBrand", rooftopId: null, step: "messaging-service", status: "Done", lastError: "twilio-forbidden", adopted: true },
        ],
      }),
    );
    const group = progress.channels[0]?.units[0];
    expect(stepNames(group)).toEqual(["Your Twilio messaging service connected", "STOP replies checked"]);
    expect(group?.groups[0]?.steps[0]?.messages).toEqual([
      "Twilio refused a request made with your API key. Check the key's permissions.",
      "The messaging service's campaign is not approved yet.",
    ]);
    const email = progress.channels[1]?.units[0];
    // Dealer-owned email: a domain is required, so the dealer's own domain is always shown.
    expect(stepNames(email)).toEqual([
      "Your SendGrid account connected",
      "Test email",
      "Email live",
      "Your own domain requested",
      "Your domain's DNS records verified",
      "Your own domain in use",
    ]);
  });

  it("Shows_the_dealers_own_domain_in_managed_mode_only_once_started", () => {
    const before = buildProgress(input());
    expect(before.channels[1]?.units[0]?.groups.map((g) => g.heading)).toEqual([undefined]);
    const after = buildProgress(input({ rows: [{ track: "EmailGroupDomain", rooftopId: null, step: "domain-requested", status: "InProgress" }] }));
    expect(after.channels[1]?.units[0]?.groups.map((g) => g.heading)).toEqual([undefined, "Your own domain"]);
  });

  it("Counts_the_dealers_own_domain_as_started_when_a_step_carries_a_message", () => {
    const progress = buildProgress(
      input({ rows: [{ track: "EmailGroupDomain", rooftopId: null, step: "domain-requested", status: "NotStarted", lastError: "own-domain-required" }] }),
    );
    const own = progress.channels[1]?.units[0]?.groups[1];
    expect(own?.heading).toBe("Your own domain");
    expect(own?.steps[0]?.messages).toEqual(["Your own email account sends only from your own domain: verify a domain first."]);
  });

  it("Shows_a_repeated_message_once_under_the_standing_step", () => {
    const progress = buildProgress(
      input({
        channels: [
          { channel: "Sms", accountMode: "DealerOwned", live: false },
          { channel: "Email", accountMode: "Managed", live: false },
        ],
        rows: [
          { track: "SmsBrand", rooftopId: null, step: "business-profile", status: "ActionRequired", lastError: "dealer-keys-not-verified" },
          { track: "SmsBrand", rooftopId: null, step: "brand", status: "ActionRequired", lastError: "dealer-keys-not-verified" },
          { track: "SmsBrand", rooftopId: null, step: "campaign", status: "ActionRequired", lastError: "dealer-keys-not-verified" },
          { track: "SmsBrand", rooftopId: null, step: "messaging-service", status: "ActionRequired", lastError: "dealer-keys-not-verified" },
        ],
      }),
    );
    expect(progress.channels[0]?.units[0]?.groups[0]?.steps[0]?.messages).toEqual([
      "Your provider keys have not been verified yet. Enter them on the Messaging providers page first.",
    ]);
  });

  it("Shows_a_stores_own_domain_under_the_store_in_email", () => {
    const progress = buildProgress(input({ rows: [{ track: "EmailRooftopDomain", rooftopId: north.rooftopId, step: "domain-requested", status: "Done" }] }));
    expect(progress.channels[1]?.units.map((u) => u.name)).toEqual(["Your dealership", "Example Motors North"]);
    expect(stepNames(progress.channels[1]?.units[1])).toEqual(["Store's own domain requested", "Store's domain DNS records verified", "Store's own domain in use"]);
  });

  it("Says_not_in_your_contract_for_the_channel_or_the_store", () => {
    const none = buildProgress(input({ entitlements: [included("email.included", "true")] }));
    expect(none.channels[0]).toMatchObject({ included: false, units: [] });
    expect(none.channels[1]?.included).toBe(true);
    // Texting only at North: the group's steps and North's are shown; South says it is not in its contract.
    const oneStore = buildProgress(input({ entitlements: [included("sms.included", "true", north.rooftopId)] }));
    const units = oneStore.channels[0]?.units ?? [];
    expect(units.map((u) => [u.name, u.notIncluded])).toEqual([
      ["Your dealership", false],
      ["Example Motors North", false],
      ["Example Motors South", true],
    ]);
    expect(units[2]?.groups).toEqual([]);
    // Not read (failed or loading): everything is shown and nothing is said about the contract.
    const unknown = buildProgress(input({ entitlements: undefined }));
    expect(unknown.channels.map((c) => c.included)).toEqual([undefined, undefined]);
    expect(unknown.channels[0]?.units).toHaveLength(3);
  });

  it("Shows_unknown_steps_statuses_tracks_and_stores_by_their_codes_last", () => {
    const onboarding = adminOnboarding([north]);
    const smsRooftop = onboarding.tracks.find((t) => t.track === "SmsRooftop");
    smsRooftop?.units[0]?.steps.unshift({ step: "carrier-lookup", status: "Done", updatedAt: null, hasProfile: null, adopted: false, reasonCode: null, message: null });
    const live = smsRooftop?.units[0]?.steps.find((s) => s.step === "live");
    if (live !== undefined) (live as { status: string }).status = "Paused";
    smsRooftop?.units.push({ rooftopId: fakeRooftopId(7), steps: [{ step: "number", status: "Done", updatedAt: null, hasProfile: null, adopted: false, reasonCode: null, message: null }] });
    onboarding.tracks.push({ track: "VoiceGroup", units: [{ rooftopId: null, steps: [{ step: "voice-number", status: "InProgress", updatedAt: null, hasProfile: null, adopted: false, reasonCode: null, message: null }] }] });
    const progress = buildProgress(input({ rooftops: [north], onboarding }));
    const texting = progress.channels[0]?.units ?? [];
    expect(stepNames(texting[1])).toEqual(["Phone number for the store", "Test text", "Texting live at this store", "carrier-lookup"]);
    expect(texting[1]?.groups[0]?.steps[2]?.status).toBe("Paused");
    expect(texting.map((u) => u.name)).toEqual(["Your dealership", "Example Motors North", "A store not on your list yet"]);
    expect(progress.other).toEqual([
      { key: "VoiceGroup:group", name: "VoiceGroup", notIncluded: false, groups: [{ key: "VoiceGroup:group", steps: [expect.objectContaining({ name: "voice-number", status: "In progress" })] }] },
    ]);
  });
});
