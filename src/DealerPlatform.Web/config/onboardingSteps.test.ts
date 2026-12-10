// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { allTrackSteps, onboardingTabs, onboardingTracks, trackSteps } from "../src/features/onboarding/stepCatalog";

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
      // Managed: every server step has its own entry, in order.
      expect(trackSteps(track, "managed").filter((d) => d.source === "step").map((d) => d.serverStep), `${track} managed`).toEqual(fromServer);
      // Bring-your-own: each server step has an entry, or is completed together with one (`standsFor`), in the server's order.
      const own = trackSteps(track, "dealerOwned").filter((d) => d.source === "step");
      const covered = own.flatMap((d) => [...(d.standsFor ?? []), d.serverStep ?? ""]);
      expect([...covered].sort(), `${track} dealerOwned`).toEqual([...fromServer].sort());
      const order = own.map((d) => fromServer.indexOf(d.serverStep ?? ""));
      expect(order, `${track} dealerOwned order`).toEqual([...order].sort((a, b) => a - b));
    }
    expect(pairs).toBe(18);
  });

  it("Marks_exactly_the_servers_manual_steps", () => {
    const manual = onboardingTracks.flatMap((track) => allTrackSteps(track).filter((d) => d.manual).map((d) => `${track}/${d.serverStep ?? ""}`));
    expect(manual.sort()).toEqual(serverManual().sort());
    expect(manual.sort()).toEqual(["EmailGroup/live", "SmsBrand/carrier-optout", "SmsRooftop/live"]);
  });

  it("Lists_the_wizards_own_steps_apart_with_their_modes", () => {
    const own = onboardingTracks.flatMap((track) =>
      allTrackSteps(track).filter((d) => d.source !== "step").map((d) => `${track}/${d.id}:${d.source}:${d.modes.join("+")}`),
    );
    expect(own).toEqual([
      "SmsBrand/business-details:profile:managed",
      "SmsBrand/subaccount:connection:managed",
      "SmsBrand/own-account:dealerAccount:dealerOwned",
      "SmsBrand/own-keys:dealerKeys:dealerOwned",
      "EmailGroup/own-email-account:dealerAccount:dealerOwned",
      "EmailGroup/own-email-keys:dealerKeys:dealerOwned",
    ]);
    // Only the bring-your-own service and the email connect step stand for other server steps: the ones the server's adoption marks
    // done with them.
    const standing = onboardingTracks.flatMap((track) => allTrackSteps(track).filter((d) => d.standsFor !== undefined).map((d) => `${track}/${d.id}:${(d.standsFor ?? []).join("+")}`));
    expect(standing).toEqual(["SmsBrand/own-service:business-profile+brand+campaign", "EmailGroup/own-connect:subuser"]);
    // And together with its own step, exactly the steps the server's adoption marks done (`OnboardingService.AdoptedSteps`,
    // `AdoptedEmailSteps`).
    const service = readFileSync(new URL("../../DealerPlatform.Crm/Onboarding/OnboardingService.cs", import.meta.url), "utf8");
    const listed = (name: string) =>
      new RegExp(`${name} =\\s*\\[([^\\]]*)\\]`).exec(service)?.[1]?.split(",").map((step) => constants.get(step.trim().replace("OnboardingSteps.", "")) ?? step.trim());
    const ownService = allTrackSteps("SmsBrand").find((d) => d.id === "own-service");
    expect([...(ownService?.standsFor ?? []), ownService?.serverStep]).toEqual(listed("AdoptedSteps"));
    const connect = allTrackSteps("EmailGroup").find((d) => d.id === "own-connect");
    expect([...(connect?.standsFor ?? []), connect?.serverStep]).toEqual(listed("AdoptedEmailSteps"));
    // The email connect step reads managed-era progress where the server does: on the SendGrid account step.
    expect(connect?.adoptedMarkerOn).toBe("subuser");
  });

  it("Step_ids_are_unique_within_each_tab_and_every_track_is_in_one_tab", () => {
    for (const [tab, tracks] of Object.entries(onboardingTabs)) {
      const ids = tracks.flatMap((track) => allTrackSteps(track).map((d) => d.id));
      expect(new Set(ids).size, tab).toBe(ids.length);
    }
    expect(Object.values(onboardingTabs).flat().sort()).toEqual([...onboardingTracks].sort());
  });

  it("Only_the_messaging_service_is_prepared_by_another_step", () => {
    const prepared = onboardingTracks.flatMap((track) => allTrackSteps(track).filter((d) => d.preparedBy !== undefined).map((d) => `${track}/${d.id}<${d.preparedBy ?? ""}`));
    expect(prepared).toEqual(["SmsBrand/messaging-service<campaign"]);
  });
});
