import { serverStep, unitOf } from "../../onboardingModel";
import type { Drift } from "../../texting/own/drift";
import type { Connection, TrackView } from "../../types";
import { dealerEmailConnection } from "../emailState";

/**
 * What the regular check (or a send) recorded about a dealer's own SendGrid account (staff guide 6.3):
 * - `webhooks-changed` (Connect account Needs attention): email is out of live; connect the account again.
 * - `sendgrid-auth-failed` (on the Done connect step, or the connection AuthFailed): email stops; enter a working key.
 * - `sendgrid-forbidden` (on the Done connect step): email stays live; the dealer restores the key's permissions (or a new key).
 */
export function emailDriftsOf(tracks: readonly TrackView[], connections: readonly Connection[]): Drift[] {
  const connect = serverStep(unitOf(tracks, "EmailGroup", null), "subdomain");
  const connection = dealerEmailConnection(connections);
  const connectTitle = "Connect account";
  const drifts: Drift[] = [];
  if (connect?.status === "ActionRequired" && connect.lastError === "webhooks-changed") {
    drifts.push({ code: "webhooks-changed", stepTitle: connectTitle, tone: "warn", repairStep: { id: "own-connect", label: "Go to Connect account" }, repair: "Connect the account again there." });
  }
  const authFailed = (connect?.status === "Done" && connect.lastError === "sendgrid-auth-failed") || connection?.status === "AuthFailed";
  if (authFailed) {
    drifts.push({
      code: "sendgrid-auth-failed",
      stepTitle: connection?.status === "AuthFailed" ? "Keys" : connectTitle,
      tone: "bad",
      repairStep: { id: "own-email-keys", label: "Go to Keys" },
      repair: "Enter a working key there.",
    });
  }
  if (connect?.status === "Done" && connect.lastError === "sendgrid-forbidden") {
    drifts.push({ code: "sendgrid-forbidden", stepTitle: connectTitle, tone: "warn", repairStep: { id: "own-email-keys", label: "Go to Keys" }, repair: "Or enter a working key there." });
  }
  return drifts;
}
