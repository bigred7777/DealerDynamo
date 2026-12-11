// @vitest-environment node
import { readdirSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import {
  adminOnboarding,
  describeStoredError,
  fakeDealerReasonMessages,
  fakeGenericReasonCode,
  fakeGenericReasonMessage,
  fakeOnboardingTrackSteps,
} from "../src/test/fixtures/adminOnboarding";
import { fakeRooftopId } from "../src/test/fixtures/tenants";

// The fake's onboarding answer must be the real server's: its step lists (`OnboardingSteps.cs`), its reason messages
// (`DealerReasonCodes.cs`) and the units `OnboardingService.GetOverviewAsync` returns.

const src = fileURLToPath(new URL("../../", import.meta.url));
const read = (path: string) => readFileSync(join(src, path), "utf8").replace(/\r\n/g, "\n");

function csFiles(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const path = join(dir, name);
    return statSync(path).isDirectory() ? csFiles(path) : name.endsWith(".cs") ? [path] : [];
  });
}

/** `Class.Name` → its string value, from the CRM's sources (following `= Other.Name;` aliases). */
function crmConstant(qualified: string): string {
  const [cls, name] = qualified.split(".");
  const file = csFiles(join(src, "DealerPlatform.Crm")).find((path) => new RegExp(`class ${cls ?? ""}\\b`).test(readFileSync(path, "utf8")));
  expect(file, qualified).toBeDefined();
  const text = readFileSync(file ?? "", "utf8");
  const literal = new RegExp(`const string ${name ?? ""} = "([^"]+)";`).exec(text);
  if (literal?.[1] !== undefined) return literal[1];
  const alias = new RegExp(`const string ${name ?? ""} = (\\w+\\.\\w+);`).exec(text);
  expect(alias, qualified).not.toBeNull();
  return crmConstant(alias?.[1] ?? "");
}

describe("the fake's onboarding answer", () => {
  it("Uses_the_servers_track_and_step_lists", () => {
    const source = read("DealerPlatform.Crm/Onboarding/OnboardingSteps.cs");
    const constants = new Map([...source.matchAll(/public const string (\w+) = "([^"]+)";/g)].map((m) => [m[1] ?? "", m[2] ?? ""]));
    const block = source.slice(source.indexOf("Steps = new Dictionary"), source.indexOf("};", source.indexOf("Steps = new Dictionary")));
    const server = [...block.matchAll(/\[OnboardingTrack\.(\w+)\] = \[([^\]]*)\]/g)].map((m): [string, string[]] => [
      m[1] ?? "",
      (m[2] ?? "").split(",").map((n: string) => constants.get(n.trim()) ?? n.trim()),
    ]);
    expect(server).toHaveLength(5);
    expect(Object.entries(fakeOnboardingTrackSteps)).toEqual(server);
  });

  it("Passes_through_exactly_the_servers_reason_codes_with_their_messages", () => {
    const source = read("DealerPlatform.Api/Endpoints/Admin/DealerReasonCodes.cs");
    const entries = [...source.matchAll(/\[([\w.]+|"[^"]+")\] = "([^"]+)",/g)].map((m) => {
      const key = m[1] ?? "";
      return [key.startsWith('"') ? key.slice(1, -1) : crmConstant(key), m[2] ?? ""] as const;
    });
    expect(entries.length).toBeGreaterThan(25);
    expect(Object.fromEntries(entries)).toEqual(fakeDealerReasonMessages);
    expect(source).toContain(`Generic = "${fakeGenericReasonCode}"`);
    expect(source).toContain(`GenericMessage = "${fakeGenericReasonMessage}"`);
    // Describe: none, listed, anything else.
    expect(describeStoredError(null)).toEqual({ reasonCode: null, message: null });
    expect(describeStoredError("  ")).toEqual({ reasonCode: null, message: null });
    expect(describeStoredError("webhooks-changed").message).toBe(fakeDealerReasonMessages["webhooks-changed"]);
    expect(describeStoredError("Twilio said 21610 for brand xyz")).toEqual({ reasonCode: fakeGenericReasonCode, message: fakeGenericReasonMessage });
  });

  it("Returns_the_servers_units_and_every_step_with_no_rows", () => {
    const stores = [
      { rooftopId: fakeRooftopId(1), name: "Example Motors North" },
      { rooftopId: fakeRooftopId(2), name: "Example Motors South" },
    ];
    const answer = adminOnboarding(stores);
    expect(answer.tracks.map((t) => `${t.track}:${t.units.map((u) => u.rooftopId ?? "group").join(",")}`)).toEqual([
      "SmsBrand:group",
      `SmsRooftop:${fakeRooftopId(1)},${fakeRooftopId(2)}`,
      "EmailGroup:group",
      "EmailRooftopDomain:",
      "EmailGroupDomain:group",
    ]);
    for (const track of answer.tracks) {
      for (const unit of track.units) {
        expect(unit.steps.map((s) => s.step)).toEqual(fakeOnboardingTrackSteps[track.track as keyof typeof fakeOnboardingTrackSteps]);
        for (const step of unit.steps) {
          expect(step).toMatchObject({ status: "NotStarted", updatedAt: null, adopted: false, reasonCode: null, message: null });
          expect(step.hasProfile).toBe(track.track === "SmsBrand" && step.step === "business-profile" ? false : null);
        }
      }
    }
  });

  it("Adds_a_stores_own_registration_and_domain_units_only_with_rows", () => {
    const stores = [
      { rooftopId: fakeRooftopId(1), name: "Example Motors North" },
      { rooftopId: fakeRooftopId(2), name: "Example Motors South" },
    ];
    const answer = adminOnboarding(stores, [
      { track: "SmsBrand", rooftopId: fakeRooftopId(2), step: "business-profile", status: "Done", profile: true },
      { track: "EmailRooftopDomain", rooftopId: fakeRooftopId(1), step: "domain-requested", status: "InProgress", lastError: "provider-outcome-unknown" },
      { track: "SmsRooftop", rooftopId: fakeRooftopId(1), step: "not-a-step", status: "Done" },
    ]);
    const units = (track: string) => answer.tracks.find((t) => t.track === track)?.units ?? [];
    expect(units("SmsBrand").map((u) => u.rooftopId)).toEqual([null, fakeRooftopId(2)]);
    expect(units("SmsBrand")[1]?.steps[0]).toMatchObject({ status: "Done", hasProfile: true });
    expect(units("EmailRooftopDomain").map((u) => u.rooftopId)).toEqual([fakeRooftopId(1)]);
    expect(units("EmailRooftopDomain")[0]?.steps[0]).toMatchObject({
      status: "InProgress",
      reasonCode: "provider-outcome-unknown",
      message: fakeDealerReasonMessages["provider-outcome-unknown"],
    });
    // A row of a step the track does not have is never shown.
    expect(units("SmsRooftop")[0]?.steps.map((s) => s.step)).toEqual(["number", "test-send", "live"]);
  });
});
