// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { onboardingTracks, trackSteps } from "../src/features/onboarding/stepCatalog";

/**
 * The wizard's step catalog must describe exactly the server's onboarding steps (`OnboardingSteps.cs`): every track, its steps in
 * order, and which are completed by hand. The server's steps are the same in managed and bring-your-own mode (the mode changes the
 * actions, not the list). The wizard's own steps (the stored business details, the Twilio account connection) are listed apart.
 */
const source = readFileSync(new URL("../../DealerPlatform.Crm/Onboarding/OnboardingSteps.cs", import.meta.url), "utf8").replace(/\r\n/g, "\n");

const constants = new Map([...source.matchAll(/public const string (\w+) = "([^"]+)";/g)].map((m) => [m[1] ?? "", m[2] ?? ""]));

function serverTracks(): Map<string, string[]> {
  const start = source.indexOf("Steps = new Dictionary");
  expect(start, "OnboardingSteps.Steps").toBeGreaterThan(-1);
  const block = source.slice(start, source.indexOf("};", start));
  const entries = block.match(/\[OnboardingTrack\.\w+\]/g)?.length ?? 0;
  const parsed = [...block.matchAll(/\[OnboardingTrack\.(\w+)\] = \[([^\]]*)\]/g)];
  expect(parsed.length, "every track entry was understood").toBe(entries);
  return new Map(
    parsed.map((m) => [
      m[1] ?? "",
      (m[2] ?? "").split(",").map((name) => {
        const value = constants.get(name.trim());
        expect(value, `OnboardingSteps.${name.trim()}`).toBeDefined();
        return value ?? "";
      }),
    ]),
  );
}

function serverManual(): string[] {
  const start = source.indexOf("Manual = new HashSet");
  expect(start, "OnboardingSteps.Manual").toBeGreaterThan(-1);
  const block = source.slice(start, source.indexOf("};", start));
  return [...block.matchAll(/\(OnboardingTrack\.(\w+), (\w+)\)/g)].map((m) => `${m[1] ?? ""}/${constants.get(m[2] ?? "") ?? ""}`);
}

describe("onboarding step catalog", () => {
  const server = serverTracks();

  it("Covers_the_servers_18_track_and_step_pairs_in_order", () => {
    expect([...server.keys()]).toEqual([...onboardingTracks]);
    let pairs = 0;
    for (const track of onboardingTracks) {
      const fromServer = server.get(track) ?? [];
      pairs += fromServer.length;
      const backed = trackSteps(track).filter((d) => d.source === "step").map((d) => d.serverStep);
      expect(backed, track).toEqual(fromServer);
    }
    expect(pairs).toBe(18);
  });

  it("Marks_exactly_the_servers_manual_steps", () => {
    const manual = onboardingTracks.flatMap((track) => trackSteps(track).filter((d) => d.manual).map((d) => `${track}/${d.serverStep ?? ""}`));
    expect(manual.sort()).toEqual(serverManual().sort());
    expect(manual.sort()).toEqual(["EmailGroup/live", "SmsBrand/carrier-optout", "SmsRooftop/live"]);
  });

  it("Lists_the_wizards_own_steps_apart", () => {
    const own = onboardingTracks.flatMap((track) => trackSteps(track).filter((d) => d.source !== "step").map((d) => `${track}/${d.id}:${d.source}`));
    expect(own).toEqual(["SmsBrand/business-details:profile", "SmsBrand/subaccount:connection"]);
    for (const track of onboardingTracks) {
      const ids = trackSteps(track).map((d) => d.id);
      expect(new Set(ids).size, track).toBe(ids.length);
    }
  });
});
