import { valueAt, type Entitlement } from "../limits/limitRows";
import { connectionStatus, dealerAccountStatus, dealerKeysStatus, profileStatus, serverStepStatus, type StepStatus } from "./onboardingStatus";
import { trackSteps, type AccountMode, type StepDefinition } from "./stepCatalog";
import type { Channel, Connection, OnboardingTrack, StepView, TrackView, UnitView } from "./types";

/** The unit of `track` for `rooftopId` (null: the whole group), or undefined when the server lists none. */
export function unitOf(tracks: readonly TrackView[], track: OnboardingTrack, rooftopId: string | null): UnitView | undefined {
  return tracks.find((t) => t.track === track)?.units.find((u) => u.rooftopId === rooftopId);
}

/** Step `name` of `unit`, as the server sent it. */
export function serverStep(unit: UnitView | undefined, name: string): StepView | undefined {
  return unit?.steps.find((s) => s.step === name);
}

/** The stores that have a texting brand unit of their own in the server's list (registered, or being registered, under their own tax ID). */
export function storeBrandUnits(tracks: readonly TrackView[]): string[] {
  return (tracks.find((t) => t.track === "SmsBrand")?.units ?? []).flatMap((u) => (u.rooftopId === null ? [] : [u.rooftopId]));
}

/**
 * The texting brand unit a store texts under, as the server decides it: its own once its own business registration is Done
 * (`business-profile` of its SmsBrand unit), otherwise the group's (null).
 */
export function brandUnitOf(tracks: readonly TrackView[], storeId: string): string | null {
  return serverStep(unitOf(tracks, "SmsBrand", storeId), "business-profile")?.status === "Done" ? storeId : null;
}

/**
 * Whether the dealer's `channel` uses the dealer's own provider account, as the server decides it: the channel's connections that
 * are not switched off decide (bring-your-own when one of them is the dealer's); with none, the contract limit
 * (`sms.dealerOwnedAccount` / `email.dealerOwnedAccount`, for the whole group) in effect at `now`.
 */
export function isDealerOwned(channel: Channel, connections: readonly Connection[], entitlements: readonly Entitlement[], now: Date): boolean {
  const live = connections.filter((c) => c.channel === channel && c.status !== "Disabled");
  if (live.length > 0) return live.some((c) => c.ownership === "Dealer");
  const key = channel === "Sms" ? "sms.dealerOwnedAccount" : "email.dealerOwnedAccount";
  return valueAt(entitlements, key, null, now.toISOString()) === "true";
}

/** Whether `channel` is in the dealer's contract at `rooftopId` (null: the whole group) at `now`: `sms.included` / `email.included`. */
export function channelIncluded(channel: Channel, entitlements: readonly Entitlement[], rooftopId: string | null, now: Date): boolean {
  return valueAt(entitlements, channel === "Sms" ? "sms.included" : "email.included", rooftopId, now.toISOString()) === "true";
}

/** A wizard step with the server's data behind it and its status. */
export interface WizardStepState {
  /** The unit the step belongs to: null for the whole group, else the store. */
  rooftopId: string | null;
  definition: StepDefinition;
  /** The server's step (for `step` and `profile` sources), or undefined. */
  view: StepView | undefined;
  status: StepStatus;
}

/** The key of a unit of a track, for tagging step state ("SmsBrand:group", "SmsRooftop:<store id>"). */
export function unitKey(track: OnboardingTrack, rooftopId: string | null): string {
  return `${track}:${rooftopId ?? "group"}`;
}

/** The key of one step of one unit (`unitKey` + step id): what an action's outcome and the rail's announcements belong to. */
export function stepKey(track: OnboardingTrack, rooftopId: string | null, stepId: string): string {
  return `${unitKey(track, rooftopId)}/${stepId}`;
}

/**
 * The wizard steps of `track` that apply in `mode`, for the unit `rooftopId` (null: the group), each with its status at `now` (the
 * server's time as the page knows it). A unit the server does not list yet has every step Not started.
 */
export function wizardSteps(
  tracks: readonly TrackView[],
  connections: readonly Connection[],
  track: OnboardingTrack,
  rooftopId: string | null,
  now: Date,
  mode: AccountMode,
): WizardStepState[] {
  const unit = unitOf(tracks, track, rooftopId);
  const channel = channelOf(track);
  return trackSteps(track, mode).map((definition) => {
    const view = definition.serverStep === null ? undefined : serverStep(unit, definition.serverStep);
    if (definition.source === "connection") return { rooftopId, definition, view, status: connectionStatus(connections, rooftopId) };
    if (definition.source === "dealerAccount") return { rooftopId, definition, view, status: dealerAccountStatus(connections, rooftopId, channel) };
    if (definition.source === "dealerKeys") return { rooftopId, definition, view, status: dealerKeysStatus(connections, rooftopId, channel) };
    if (definition.source === "profile") return { rooftopId, definition, view, status: profileStatus(view) };
    const empty: StepView = {
      step: definition.serverStep ?? definition.id,
      status: "NotStarted",
      id: null,
      providerRef: null,
      lastError: null,
      updatedAt: null,
      updatedBy: null,
      rowVersion: null,
      hasProfile: null,
      profileRowVersion: null,
      adopted: false,
    };
    const preparer = definition.preparedBy === undefined ? undefined : serverStep(unit, definition.preparedBy);
    // Bring-your-own: a messaging service (or, for email, the SendGrid account step) done without the adoption marker was set up
    // in managed mode. It is not this mode's progress, and connecting the dealer's own account over it is refused: engineering
    // switches modes.
    const marked = definition.adoptedMarkerOn === undefined ? view : serverStep(unit, definition.adoptedMarkerOn);
    if (definition.standsFor !== undefined && marked?.status === "Done" && !marked.adopted) {
      return { rooftopId, definition, view, status: { state: "needsAttention", words: "Needs attention", code: "mode-switch-not-supported", polls: false } };
    }
    return { rooftopId, definition, view, status: serverStepStatus(view ?? empty, { definition, preparer, now }) };
  });
}

/** The channel a track belongs to. */
export function channelOf(track: OnboardingTrack): Channel {
  return track === "SmsBrand" || track === "SmsRooftop" ? "Sms" : "Email";
}

/** The URL segment of a track for the step endpoint (`sms-brand`); the server accepts this form. */
export function trackSegment(track: OnboardingTrack): string {
  return track.replace(/([a-z])([A-Z])/g, "$1-$2").toLowerCase();
}
