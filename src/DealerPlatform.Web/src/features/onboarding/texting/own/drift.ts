import { serverStep, unitOf } from "../../onboardingModel";
import { dealerConnectionOf } from "../../onboardingStatus";
import type { Connection, TrackView } from "../../types";

/** One problem the regular check (or a send) found in the dealer's own Twilio account, and where it is repaired. */
export interface Drift {
  code: string;
  /** The step it shows on, and the step that repairs it (both by id). */
  stepTitle: string;
  repairStep?: { id: string; label: string } | undefined;
  tone: "warn" | "bad" | "info";
  /** What to do there, in the guide's words. */
  repair?: string | undefined;
}

/**
 * What the reconciler (or a refused send) recorded about a dealer's own Twilio account (staff guide section 6.2):
 * - `webhooks-changed` (messaging service Needs attention): texting is out of live; connect the same service again.
 * - `adopted-service-missing`: out of live; nothing to repair here (the service cannot be swapped in this release).
 * - `twilio-auth-failed` (on the Done messaging service, or the connection AuthFailed): texting stops; enter working keys.
 * - `twilio-forbidden` (on the Done messaging service): texting stays live; the dealer checks the key's permissions (or new keys).
 * - `campaign-not-approved` (on the Done campaign, not a step of this wizard): information, texting stays live.
 */
export function driftsOf(tracks: readonly TrackView[], connections: readonly Connection[], rooftopId: string | null): Drift[] {
  const unit = unitOf(tracks, "SmsBrand", rooftopId);
  const service = serverStep(unit, "messaging-service");
  const campaign = serverStep(unit, "campaign");
  const connection = dealerConnectionOf(connections, rooftopId);
  const drifts: Drift[] = [];
  const serviceStep = "Choose messaging service";
  if (service?.status === "ActionRequired" && service.lastError === "webhooks-changed") {
    drifts.push({ code: "webhooks-changed", stepTitle: serviceStep, tone: "warn", repairStep: { id: "own-service", label: "Go to Choose messaging service" }, repair: "Connect the same service again there." });
  }
  if (service?.status === "ActionRequired" && service.lastError === "adopted-service-missing") {
    drifts.push({ code: "adopted-service-missing", stepTitle: serviceStep, tone: "bad" });
  }
  const authFailed = (service?.status === "Done" && service.lastError === "twilio-auth-failed") || connection?.status === "AuthFailed";
  if (authFailed) {
    drifts.push({ code: "twilio-auth-failed", stepTitle: connection?.status === "AuthFailed" ? "Keys" : serviceStep, tone: "bad", repairStep: { id: "own-keys", label: "Go to Keys" }, repair: "Enter working keys there." });
  }
  if (service?.status === "Done" && service.lastError === "twilio-forbidden") {
    drifts.push({ code: "twilio-forbidden", stepTitle: serviceStep, tone: "warn", repairStep: { id: "own-keys", label: "Go to Keys" }, repair: "Or enter working keys there." });
  }
  if (campaign?.status === "Done" && campaign.lastError === "campaign-not-approved") {
    drifts.push({ code: "campaign-not-approved", stepTitle: "the dealer's campaign (in Twilio)", tone: "info", repair: "Texting stays live for now." });
  }
  return drifts;
}

