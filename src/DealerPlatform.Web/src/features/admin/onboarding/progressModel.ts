import type { components } from "../../../api/schema";
import { onboardingTracks, serverStepsInMode, type AccountMode, type OnboardingTrack } from "../../onboarding/stepCatalog";
import { channelIncluded, channelIncludedAnywhere, type ContractChannel } from "../../shared/contract";

export type AdminOnboarding = components["schemas"]["AdminOnboardingView"];
export type AdminStep = components["schemas"]["AdminStepView"];
type AdminUnit = components["schemas"]["AdminUnitView"];
type AdminChannel = components["schemas"]["AdminChannelView"];
type AdminRooftop = components["schemas"]["AdminRooftopView"];
type AdminEntitlement = components["schemas"]["AdminEntitlementView"];

/** The six statuses in words: the staff wizard's words, so a dealer and staff viewing as the dealer read the same (a test ties them). */
export const statusWords: Readonly<Record<AdminStep["status"], string>> = {
  NotStarted: "Not started",
  InProgress: "In progress",
  WaitingOnProvider: "Waiting",
  ActionRequired: "Needs attention",
  Failed: "Failed",
  Done: "Done",
};

/** A status in words; one the page does not know is shown by its code, never dropped. */
export function statusText(status: string): string {
  return (statusWords as Readonly<Record<string, string>>)[status] ?? status;
}

/**
 * What each server step is called for the dealer, per account mode, keyed `track/step`: exactly the steps shown in that mode
 * (`serverStepsInMode`; `config/onboardingSteps.test.ts` checks both against the server's `OnboardingSteps`). A store's own registration
 * uses the SmsBrand names.
 */
export const dealerStepNames: Readonly<Record<AccountMode, Readonly<Record<string, string>>>> = {
  managed: {
    "SmsBrand/business-profile": "Business registration with Twilio",
    "SmsBrand/brand": "Brand registration with the carriers",
    "SmsBrand/campaign": "Texting campaign approval",
    "SmsBrand/messaging-service": "Texting connected to DealerDynamo",
    "SmsBrand/carrier-optout": "STOP replies checked",
    "SmsRooftop/number": "Phone number for the store",
    "SmsRooftop/test-send": "Test text",
    "SmsRooftop/live": "Texting live at this store",
    "EmailGroup/subuser": "Your SendGrid account set up by DealerDynamo",
    "EmailGroup/subdomain": "Sending domain",
    "EmailGroup/test-send": "Test email",
    "EmailGroup/live": "Email live",
    "EmailGroupDomain/domain-requested": "Your own domain requested",
    "EmailGroupDomain/domain-verified": "Your domain's DNS records verified",
    "EmailGroupDomain/live": "Your own domain in use",
    "EmailRooftopDomain/domain-requested": "Store's own domain requested",
    "EmailRooftopDomain/domain-verified": "Store's domain DNS records verified",
    "EmailRooftopDomain/live": "Store's own domain in use",
  },
  dealerOwned: {
    "SmsBrand/messaging-service": "Your Twilio messaging service connected",
    "SmsBrand/carrier-optout": "STOP replies checked",
    "SmsRooftop/number": "Store's number chosen from your messaging service",
    "SmsRooftop/test-send": "Test text",
    "SmsRooftop/live": "Texting live at this store",
    "EmailGroup/subdomain": "Your SendGrid account connected",
    "EmailGroup/test-send": "Test email",
    "EmailGroup/live": "Email live",
    "EmailGroupDomain/domain-requested": "Your own domain requested",
    "EmailGroupDomain/domain-verified": "Your domain's DNS records verified",
    "EmailGroupDomain/live": "Your own domain in use",
    "EmailRooftopDomain/domain-requested": "Store's own domain requested",
    "EmailRooftopDomain/domain-verified": "Store's domain DNS records verified",
    "EmailRooftopDomain/live": "Store's own domain in use",
  },
};

/** One step as the page shows it. */
export interface ProgressStep {
  key: string;
  name: string;
  /** The status in words (or its code). */
  status: string;
  /** The server's status, for the label's tone. */
  serverStatus: string;
  updatedAt: string | null;
  /** The server's messages as given: the step's own, then (bring-your-own) those of the steps it stands for. */
  messages: string[];
}

/** A run of steps inside a unit, with a heading when the unit has more than one kind. */
export interface ProgressGroup {
  key: string;
  heading?: string;
  steps: ProgressStep[];
}

/** The whole dealership or one store, within a channel. */
export interface ProgressUnit {
  key: string;
  name: string;
  /** The channel is not in this store's contract: no steps, a line instead. */
  notIncluded: boolean;
  groups: ProgressGroup[];
}

/** A unit of a track the page does not know. */
export type OtherUnit = ProgressUnit & { notIncluded: false };

export interface ChannelProgress {
  channel: ContractChannel;
  name: "Texting" | "Email";
  /** In the contract anywhere; undefined when the contract could not be read (everything is shown). */
  included: boolean | undefined;
  units: ProgressUnit[];
}

export interface Progress {
  channels: ChannelProgress[];
  /** Tracks the page does not know, shown by their codes: no channel, so never "not in your contract". */
  other: OtherUnit[];
}

export interface ProgressInput {
  onboarding: AdminOnboarding;
  rooftops: readonly AdminRooftop[];
  channels: readonly AdminChannel[];
  /** Undefined when not read (loading or failed). */
  entitlements: readonly AdminEntitlement[] | undefined;
  now: Date;
}

export const groupName = "Your dealership";
export const unlistedStoreName = "A store not on your list yet";

/**
 * Where each track's units go on the page, in one place (a new server track fails typing here until it is placed): its channel, and
 * whether it has a unit for the whole dealership (`group`) or for stores (`store`). The order within a unit is `onboardingTracks`'.
 */
const trackLayout: Readonly<Record<OnboardingTrack, { channel: ContractChannel; group: boolean; store: boolean }>> = {
  SmsBrand: { channel: "Sms", group: true, store: true },
  SmsRooftop: { channel: "Sms", group: false, store: true },
  EmailGroup: { channel: "Email", group: true, store: false },
  EmailRooftopDomain: { channel: "Email", group: false, store: true },
  EmailGroupDomain: { channel: "Email", group: true, store: false },
};
const isKnownTrack = (track: string): track is OnboardingTrack => (onboardingTracks as readonly string[]).includes(track);
const tracksOf = (channel: ContractChannel, level: "group" | "store") =>
  onboardingTracks.filter((track) => trackLayout[track].channel === channel && trackLayout[track][level]);
const sameId = (a: string | null, b: string | null) => (a ?? "").toLowerCase() === (b ?? "").toLowerCase();

function modeOf(channels: readonly AdminChannel[], channel: ContractChannel): AccountMode {
  // The server always lists both channels; a missing one is read as managed (its default when nothing is the dealer's).
  return channels.find((c) => c.channel === channel)?.accountMode === "DealerOwned" ? "dealerOwned" : "managed";
}

function step(key: string, name: string, view: AdminStep, messages: string[]): ProgressStep {
  return { key, name, status: statusText(view.status), serverStatus: view.status, updatedAt: view.updatedAt, messages };
}

/**
 * The steps of one unit shown in `mode`: the steps of the mode in the server's order, each with its message and (bring-your-own) the
 * messages of the steps it stands for, which are not shown themselves; then any step the catalog does not know, by its code.
 */
function unitSteps(track: OnboardingTrack, unit: AdminUnit, mode: AccountMode, keyPrefix: string): ProgressStep[] {
  const shown = serverStepsInMode(track, mode);
  const known = new Set([...serverStepsInMode(track, "managed"), ...serverStepsInMode(track, "dealerOwned")].flatMap((s) => [s.step, ...s.standsFor]));
  const names = dealerStepNames[mode];
  const listed: ProgressStep[] = [];
  const unknown: ProgressStep[] = [];
  for (const view of unit.steps) {
    const key = `${keyPrefix}/${view.step}`;
    const entry = shown.find((s) => s.step === view.step);
    if (entry !== undefined) {
      const stoodFor = entry.standsFor.flatMap((name) => unit.steps.find((s) => s.step === name)?.message ?? []);
      const own = view.message === null ? [] : [view.message];
      const messages = [...new Set([...own, ...stoodFor])];
      listed.push(step(key, names[`${track}/${view.step}`] ?? view.step, view, messages));
    } else if (!known.has(view.step)) {
      unknown.push(step(key, view.step, view, view.message === null ? [] : [view.message]));
    }
  }
  return [...listed, ...unknown];
}

function unitsOf(onboarding: AdminOnboarding, track: string): readonly AdminUnit[] {
  return onboarding.tracks.find((t) => t.track === track)?.units ?? [];
}

/** The page's model: per channel the dealership's steps, then each store's in the overview's (name) order, then stores not listed. */
export function buildProgress({ onboarding, rooftops, channels, entitlements, now }: ProgressInput): Progress {
  const storeIds = rooftops.map((r) => r.rooftopId);

  function storeOrder(units: readonly { rooftopId: string | null }[]): string[] {
    const ids = units.flatMap((u) => (u.rooftopId === null ? [] : [u.rooftopId]));
    const listed = storeIds.filter((id) => ids.some((other) => sameId(other, id)));
    const unlisted = ids.filter((id) => !storeIds.some((other) => sameId(other, id)));
    return [...listed, ...[...new Set(unlisted)]];
  }
  const storeName = (id: string) => rooftops.find((r) => sameId(r.rooftopId, id))?.name ?? unlistedStoreName;

  function channelProgress(channel: ContractChannel): ChannelProgress {
    const mode = modeOf(channels, channel);
    const name = channel === "Sms" ? "Texting" : "Email";
    const included = entitlements === undefined ? undefined : channelIncludedAnywhere(channel, entitlements, storeIds, now);
    if (included === false) return { channel, name, included, units: [] };
    const storeIncluded = (id: string) => entitlements === undefined || channelIncluded(channel, entitlements, id, now);
    const groupOf = (track: OnboardingTrack) => unitsOf(onboarding, track).find((u) => u.rooftopId === null);
    const storeUnitOf = (track: OnboardingTrack, id: string) => unitsOf(onboarding, track).find((u) => u.rooftopId !== null && sameId(u.rooftopId, id));
    const runOf = (track: OnboardingTrack, unit: AdminUnit | undefined, key: string, heading?: string): ProgressGroup[] => {
      if (unit === undefined) return [];
      const steps = unitSteps(track, unit, mode, `${track}:${key}`);
      return steps.length === 0 ? [] : [{ key: `${track}:${key}`, ...(heading === undefined ? {} : { heading }), steps }];
    };

    const groupTracks = tracksOf(channel, "group");
    const storeTracks = tracksOf(channel, "store");

    const groupGroups = groupTracks.flatMap((track) => {
      const unit = groupOf(track);
      if (track === "EmailGroupDomain") {
        // The dealer's own domain: optional when managed (shown once started: a step past Not started, or one carrying a message, such
        // as a refusal recorded on a step that is still Not started), needed with the dealer's own account (always shown).
        const started = unit?.steps.some((s) => s.status !== "NotStarted" || s.message !== null) ?? false;
        return mode === "dealerOwned" || started ? runOf(track, unit, "group", "Your own domain") : [];
      }
      return runOf(track, unit, "group");
    });
    const units: ProgressUnit[] = groupGroups.length === 0 ? [] : [{ key: `${channel}:group`, name: groupName, notIncluded: false, groups: groupGroups }];

    const storeUnits = storeTracks.flatMap((track) => unitsOf(onboarding, track).filter((u) => u.rooftopId !== null));
    for (const id of storeOrder(storeUnits)) {
      const key = `${channel}:${id}`;
      if (!storeIncluded(id)) {
        units.push({ key, name: storeName(id), notIncluded: true, groups: [] });
        continue;
      }
      let groups: ProgressGroup[];
      if (channel === "Sms") {
        const registration = runOf("SmsBrand", storeUnitOf("SmsBrand", id), id, "Registered under this store's own tax ID");
        const texting = runOf("SmsRooftop", storeUnitOf("SmsRooftop", id), id, registration.length > 0 ? "Texting at this store" : undefined);
        groups = [...registration, ...texting];
      } else {
        // A store's own domain: the server returns a store's unit only once it has a row (someone started it), so it always shows.
        groups = runOf("EmailRooftopDomain", storeUnitOf("EmailRooftopDomain", id), id);
      }
      units.push({ key, name: storeName(id), notIncluded: false, groups });
    }
    return { channel, name, included, units };
  }

  const other: OtherUnit[] = onboarding.tracks
    .filter((t) => !isKnownTrack(t.track))
    .flatMap((t) =>
      t.units.map((unit) => {
        const key = `${t.track}:${unit.rooftopId ?? "group"}`;
        const steps = unit.steps.map((view) => step(`${key}/${view.step}`, view.step, view, view.message === null ? [] : [view.message]));
        const name = unit.rooftopId === null ? t.track : `${t.track}, ${storeName(unit.rooftopId)}`;
        return { key, name, notIncluded: false as const, groups: [{ key, steps }] };
      }),
    );

  return { channels: [channelProgress("Sms"), channelProgress("Email")], other };
}
