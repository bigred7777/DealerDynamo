import { describe, expect, it } from "vitest";
import type { StepView, TrackView } from "../types";
import { anyDomainInUse, dmarcStateOf, goLiveConditions, storeLines, storeSendsEmail, usableDomain } from "./emailState";

const north = "00000000-0000-4000-9000-000000000001";
const south = "00000000-0000-4000-9000-000000000002";
const step = (name: string, status: StepView["status"] = "Done", extra: Partial<StepView> = {}): StepView => ({
  step: name,
  status,
  id: status === "NotStarted" ? null : `id-${name}`,
  providerRef: null,
  lastError: null,
  updatedAt: null,
  updatedBy: null,
  rowVersion: null,
  hasProfile: null,
  profileRowVersion: null,
  adopted: false,
  ...extra,
});
const domain = (name: string) => [step("domain-requested", "Done", { providerRef: name }), step("domain-verified"), step("live")];
function tracks({ group = [] as StepView[], groupDomain = [] as StepView[], northDomain = undefined as StepView[] | undefined } = {}): TrackView[] {
  return [
    { track: "EmailGroup", units: [{ rooftopId: null, steps: group }] },
    { track: "EmailRooftopDomain", units: northDomain === undefined ? [] : [{ rooftopId: north, steps: northDomain }] },
    { track: "EmailGroupDomain", units: [{ rooftopId: null, steps: groupDomain }] },
  ];
}
const adopted = [step("subuser", "Done", { adopted: true }), step("subdomain", "Done", { adopted: true })];

describe("email state (the server's live rule, ChannelLiveStatus)", () => {
  it("Managed_store_sends_once_the_group_track_is_done_or_from_a_verified_own_domain_before_sign_off", () => {
    const managedBase = [step("subuser"), step("subdomain")];
    expect(storeSendsEmail(tracks({ group: managedBase }), north, "managed")).toBe(false);
    expect(storeSendsEmail(tracks({ group: [...managedBase, step("test-send"), step("live")] }), north, "managed")).toBe(true);
    // A store's own domain, verified: it sends before the test email and Go live (the server's rule).
    expect(storeSendsEmail(tracks({ group: managedBase, northDomain: domain("n.example.com") }), north, "managed")).toBe(true);
    expect(storeSendsEmail(tracks({ group: managedBase, northDomain: domain("n.example.com") }), south, "managed")).toBe(false);
  });

  it("Dealer_owned_store_needs_all_four_conditions_and_its_own_or_the_group_domain", () => {
    const all = [...adopted, step("test-send"), step("live")];
    expect(storeSendsEmail(tracks({ group: all, northDomain: domain("n.example.com") }), north, "dealerOwned")).toBe(true);
    expect(storeSendsEmail(tracks({ group: all, northDomain: domain("n.example.com") }), south, "dealerOwned")).toBe(false);
    expect(storeSendsEmail(tracks({ group: all, groupDomain: domain("g.example.com") }), south, "dealerOwned")).toBe(true);
    // Managed-era steps (not adopted) never count.
    expect(storeSendsEmail(tracks({ group: [step("subuser"), step("subdomain"), step("test-send"), step("live")], groupDomain: domain("g.example.com") }), south, "dealerOwned")).toBe(false);
    // A domain track counts only when wholly done.
    expect(usableDomain(tracks({ northDomain: [step("domain-requested", "Done", { providerRef: "n.example.com" }), step("domain-verified")] }), north)).toBeUndefined();
    expect(anyDomainInUse(tracks({ northDomain: domain("n.example.com") }), [north, south])).toBe(true);
  });

  it("Go_live_conditions_and_store_lines_say_each_state_in_words", () => {
    const t = tracks({ group: [...adopted, step("test-send", "WaitingOnProvider")], northDomain: domain("n.example.com") });
    const conditions = goLiveConditions(t, [north, south], (id) => (id === north ? "North" : "South"));
    expect(conditions.map((c) => [c.id, c.met])).toEqual([
      ["connected", true],
      ["domain", true],
      ["test", false],
      ["signedOff", false],
    ]);
    expect(conditions[1]?.words).toBe("Done for North. Other stores need a domain of their own, or the dealer's domain.");
    expect(storeLines(t, [{ id: north, name: "North" }, { id: south, name: "South" }]).map((l) => l.words)).toEqual([
      "Not live yet: waiting for the test email to be delivered, staff sign-off",
      "Not live: needs its own domain",
    ]);
  });

  it("Dmarc_state_comes_from_the_verify_step", () => {
    expect(dmarcStateOf(undefined)).toBe("notChecked");
    expect(dmarcStateOf(step("domain-verified", "ActionRequired", { lastError: "domain-not-verified" }))).toBe("notChecked");
    expect(dmarcStateOf(step("domain-verified", "ActionRequired", { lastError: "dmarc-missing" }))).toBe("missing");
    expect(dmarcStateOf(step("domain-verified", "InProgress", { lastError: "dmarc-lookup-unavailable" }))).toBe("unavailable");
    expect(dmarcStateOf(step("domain-verified"))).toBe("found");
  });
});
