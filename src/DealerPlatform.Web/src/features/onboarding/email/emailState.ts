import { serverStep, stepKey, unitOf } from "../onboardingModel";
import { dealerConnectionOf } from "../onboardingStatus";
import type { AccountMode } from "../stepCatalog";
import type { Connection, OnboardingTrack, StepView, TrackView } from "../types";
import type { ActionOutcome } from "../useProvisioningAction";
import type { DmarcState } from "./DnsRecordsTable";

/** The server's steps of the own-domain tracks (`OnboardingSteps`), in order. */
const domainSteps = ["domain-requested", "domain-verified", "live"] as const;
const groupSteps = ["subuser", "subdomain", "test-send", "live"] as const;

/** The own-domain track of a unit: the group's (null) or a store's. */
export const domainTrackOf = (rooftopId: string | null): OnboardingTrack => (rooftopId === null ? "EmailGroupDomain" : "EmailRooftopDomain");

const done = (tracks: readonly TrackView[], track: OnboardingTrack, rooftopId: string | null, step: string) =>
  serverStep(unitOf(tracks, track, rooftopId), step)?.status === "Done";

/** Whether every step of a unit's track is Done (what the server's live check and From addresses read, not just the last step). */
function trackDone(tracks: readonly TrackView[], track: OnboardingTrack, rooftopId: string | null, steps: readonly string[]): boolean {
  return steps.every((step) => done(tracks, track, rooftopId, step));
}

/** Whether the unit's own domain is verified and in use: its whole own-domain track Done. */
export function domainInUse(tracks: readonly TrackView[], rooftopId: string | null): boolean {
  return trackDone(tracks, domainTrackOf(rooftopId), rooftopId, domainSteps);
}

/** The unit's requested domain (the `domain-requested` step's ProviderRef once Done), or undefined. */
export function requestedDomain(tracks: readonly TrackView[], rooftopId: string | null): string | undefined {
  const requested = serverStep(unitOf(tracks, domainTrackOf(rooftopId), rooftopId), "domain-requested");
  return requested?.status === "Done" && requested.providerRef !== null && requested.providerRef !== "" ? requested.providerRef : undefined;
}

/**
 * One request of the unit's domain: the `domain-requested` row's domain and last change (`domain|updatedAt`), or undefined when either
 * is missing. Another domain, or the same domain requested again (here, in another tab or by someone else), is another request: a check
 * or a confirmation made for one request is not taken for the next.
 */
export function domainRequestOf(tracks: readonly TrackView[], rooftopId: string | null): string | undefined {
  const requested = serverStep(unitOf(tracks, domainTrackOf(rooftopId), rooftopId), "domain-requested");
  const domain = requestedDomain(tracks, rooftopId);
  if (domain === undefined || requested?.updatedAt == null || requested.updatedAt === "") return undefined;
  return `${domain}|${requested.updatedAt}`;
}

/** The domain a store sends from in its own right: its own domain in use, else the dealer's (the group's) domain in use. */
export function usableDomain(tracks: readonly TrackView[], storeId: string): { domain: string | undefined; whose: "store" | "group" } | undefined {
  if (domainInUse(tracks, storeId)) return { domain: requestedDomain(tracks, storeId), whose: "store" };
  if (domainInUse(tracks, null)) return { domain: requestedDomain(tracks, null), whose: "group" };
  return undefined;
}

/** Whether any unit (the group, or any store) has its own domain in use: what the dealer-owned sign-off needs (`own-domain-required`). */
export function anyDomainInUse(tracks: readonly TrackView[], storeIds: readonly string[]): boolean {
  return domainInUse(tracks, null) || storeIds.some((id) => domainInUse(tracks, id));
}

/** Bring-your-own: the dealer's account is connected (the group's SendGrid account and connect steps Done, with the adoption marker). */
export function accountConnected(tracks: readonly TrackView[]): boolean {
  const unit = unitOf(tracks, "EmailGroup", null);
  return ["subuser", "subdomain"].every((step) => {
    const view = serverStep(unit, step);
    return view?.status === "Done" && view.adopted;
  });
}

/**
 * Whether a store sends email now, by the server's rule (`ChannelLiveStatus.EmailLive`) in the dealer's mode:
 * - managed: the group's whole email track Done, or a domain in use for the store (its own or the dealer's) with the SendGrid account
 *   and the sending domain Done (so a verified own domain sends before the test email and the sign-off);
 * - bring-your-own: all four conditions (see `goLiveConditions`) for that store.
 * (Contract, settings and the dealer's status still apply when a message is sent.)
 */
export function storeSendsEmail(tracks: readonly TrackView[], storeId: string, mode: AccountMode): boolean {
  const domain = usableDomain(tracks, storeId) !== undefined;
  if (mode === "dealerOwned") {
    return accountConnected(tracks) && domain && done(tracks, "EmailGroup", null, "test-send") && done(tracks, "EmailGroup", null, "live");
  }
  return trackDone(tracks, "EmailGroup", null, groupSteps) || (domain && done(tracks, "EmailGroup", null, "subuser") && done(tracks, "EmailGroup", null, "subdomain"));
}

/** One of the four conditions for a dealer-owned store to send email, with its state in words. */
export interface GoLiveCondition {
  id: "connected" | "domain" | "test" | "signedOff";
  label: string;
  met: boolean;
  /** The state in words ("Done", "Not yet: ..."). */
  words: string;
}

/**
 * The four conditions for a store of a dealer-owned email channel to send (staff guide 6.3; `ChannelLiveStatus`), each with its state,
 * from the onboarding the console already reads. The domain condition is the group-wide one the sign-off needs (any unit's domain in
 * use); each store also needs a domain of its own or the dealer's (`storeLines`).
 */
export function goLiveConditions(tracks: readonly TrackView[], storeIds: readonly string[], storeName: (id: string) => string): GoLiveCondition[] {
  const connected = accountConnected(tracks);
  const groupDomain = domainInUse(tracks, null) ? requestedDomain(tracks, null) : undefined;
  const storesWithOwn = storeIds.filter((id) => domainInUse(tracks, id));
  const domainWords =
    groupDomain !== undefined
      ? `Done: ${groupDomain}, the dealer's domain, covers every store.`
      : storesWithOwn.length > 0
        ? `Done for ${storesWithOwn.map(storeName).join(", ")}. Other stores need a domain of their own, or the dealer's domain.`
        : "Not yet: verify the dealer's domain or a store's own domain.";
  const test = done(tracks, "EmailGroup", null, "test-send");
  const signedOff = done(tracks, "EmailGroup", null, "live");
  return [
    { id: "connected", label: "The dealer's SendGrid account is connected", met: connected, words: connected ? "Done" : "Not yet: finish Connect account." },
    { id: "domain", label: "A verified domain of the dealer's own", met: groupDomain !== undefined || storesWithOwn.length > 0, words: domainWords },
    { id: "test", label: "The test email was delivered", met: test, words: test ? "Done" : "Not yet: send the test email and wait until it is delivered." },
    { id: "signedOff", label: "Staff signed off email for the group", met: signedOff, words: signedOff ? "Done" : "Not yet: this step." },
  ];
}

/**
 * Each store's email state in words, bring-your-own: live, or why not ("Not live: needs its own domain"). A store whose conditions
 * hold is not called live while the dealer's `connection` is not Active (Draft, or AuthFailed): nothing is sent then.
 */
export function storeLines(
  tracks: readonly TrackView[],
  stores: readonly { id: string; name: string }[],
  connection?: Connection,
): { id: string; name: string; words: string }[] {
  const waitingFor: Readonly<Record<GoLiveCondition["id"], string>> = {
    connected: "the account to be connected",
    domain: "a domain",
    test: "the test email to be delivered",
    signedOff: "staff sign-off",
  };
  const missing = goLiveConditions(tracks, stores.map((s) => s.id), () => "")
    .filter((c) => c.id !== "domain" && !c.met)
    .map((c) => waitingFor[c.id]);
  return stores.map((store) => ({
    id: store.id,
    name: store.name,
    words:
      usableDomain(tracks, store.id) === undefined
        ? "Not live: needs its own domain"
        : storeSendsEmail(tracks, store.id, "dealerOwned")
          ? connection === undefined || connection.status === "Active"
            ? "Live"
            : "Not sending: the dealer's SendGrid connection is not switched on, or SendGrid refuses its key (see the Keys step)"
          : `Not live yet: waiting for ${missing.join(", ")}`,
  }));
}

/** The dealer's own SendGrid connection (bring-your-own), when there is one. */
export const dealerEmailConnection = (connections: readonly Connection[]) => dealerConnectionOf(connections, null, "Email");

/** Where the DMARC check stands, from the domain's verify step: the server checks DMARC only once SendGrid has found the records. */
export function dmarcStateOf(verify: StepView | undefined): DmarcState {
  if (verify?.status === "Done" && verify.lastError === null) return "found";
  if (verify?.lastError === "dmarc-missing") return "missing";
  if (verify?.lastError === "dmarc-lookup-unavailable") return "unavailable";
  return verify?.status === "Done" ? "found" : "notChecked";
}

/**
 * The unit's `domain-verified` step when its last write is a check of the domain requested now, else undefined. Another domain
 * requested before verification leaves the row of the earlier domain's check (the server rewrites only `domain-requested`), so a row
 * older than the request (or as old) is not this domain's: its result is not shown as the new domain's, and the new domain's first
 * check is confirmed. The server does not stamp a check that leaves the row as it was, so a check of the new domain that ends exactly
 * as the earlier one did still looks older than the request: `checkedHere` (this person checked this very request, in this
 * session: `ActionStore.checkedRequest`) makes such a row this domain's. After a reload it reads as "not checked yet": the cautious side.
 */
export function checkOfRequestedDomain(tracks: readonly TrackView[], rooftopId: string | null, checkedHere = false): StepView | undefined {
  const unit = unitOf(tracks, domainTrackOf(rooftopId), rooftopId);
  const requested = serverStep(unit, "domain-requested");
  const verify = serverStep(unit, "domain-verified");
  if (verify === undefined || verify.id === null || verify.status === "NotStarted") return undefined;
  if (verify.status === "Done" || checkedHere) return verify;
  if (requested?.updatedAt == null || verify.updatedAt == null) return undefined;
  return Date.parse(verify.updatedAt) > Date.parse(requested.updatedAt) ? verify : undefined;
}

/** The verify step's key for a unit (the action store's key for its checks). */
export function verifyStepKey(rooftopId: string | null): string {
  return stepKey(domainTrackOf(rooftopId), rooftopId, rooftopId === null ? "group-domain-verified" : "store-domain-verified");
}

/** The verify action's refusals that mean the check itself ran and its result is on the step's row (SendGridProvisioning.OwnDomainVerifyAsync). */
const checkResults: ReadonlySet<string> = new Set(["domain-not-verified", "dmarc-missing", "dmarc-lookup-unavailable", "provider-object-missing"]);

/** Whether a verify run's answer means the server checked the domain and recorded what it found (a success, or one of `checkResults`). */
export function checkRan(outcome: ActionOutcome<unknown>): boolean {
  return outcome.kind === "done" || (outcome.kind === "refused" && outcome.code !== undefined && checkResults.has(outcome.code));
}
