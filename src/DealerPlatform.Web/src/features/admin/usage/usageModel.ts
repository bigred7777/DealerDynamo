import type { components } from "../../../api/schema";
import { formatDate } from "../../../app/dates";
import { limitCatalog } from "../../limits/limitCatalog";
import { formatMonth, formatNumber, formatValue, usageFigures, valueAt, type EntitlementPeriod } from "../../limits/limitRows";
import { channelIncluded } from "../../shared/contract";
import type { AdminOverview } from "../area/useAdminOverview";

/**
 * The dealer's usage this month, per store and channel, in the dealer's voice. The figures come from the server
 * (`/api/admin/usage/stores`) and are measured with the staff console's own rule (`usageFigures`). The contract decides what the server
 * cannot say: a channel the contract does not include comes back "unlimited", so whether it is included is read from the entitlements
 * (`channelIncluded`), and so is `allowance.blockEssential`, which decides which messages stop (`AllowanceGate`: automated and
 * marketing always; transactional and conversational too when it is on; system texts, STOP and HELP replies, never). Pure.
 */

export type StoreUsage = components["schemas"]["AdminStoreUsageView"];
type UsageView = components["schemas"]["AdminUsageView"];

export type ChannelUsageKind = "allowance" | "noLimit" | "noLimitOrNotIncluded" | "notIncluded" | "unreadable";

export interface ChannelUsage {
  key: string;
  /** "Texting", "Email", or the server's code for a channel this app does not know. */
  name: string;
  kind: ChannelUsageKind;
  /** "1,234 texts sent this month". */
  count: string;
  units: number;
  /** For kind "allowance". */
  allowance: number | null;
  percent: number | undefined;
  /** The allowance in words ("10,000 texts", "No limit", "No limit or not in your contract"), or undefined when not shown. */
  allowanceText: string | undefined;
  /** The bar's words: "8,214 of 10,000 texts, 82%". */
  barText: string | undefined;
  /** "Texts sent this month at Example Motors North". */
  barLabel: string;
  tone: "info" | "warn" | "bad";
  /** Dated marks ("Warned at 80% on 9 Dec 2026"), only while the figures are at or past them. */
  marks: string[];
  /** What happens at the allowance, or why there is no bar. */
  lines: string[];
}

export interface UnitUsage {
  key: string;
  name: string;
  rooftopId: string | null;
  channels: ChannelUsage[];
}

export interface UsageModel {
  units: UnitUsage[];
  /** "Figures are for December 2026. Each store's month follows that store's own time zone." Undefined with nothing shown. */
  monthNote: string | undefined;
  /** The contract could not be read, so "not in your contract" cannot be told apart from "no limit". */
  contractUnknown: boolean;
}

export const groupUnitName = "Messages not tied to a store";
export const unlistedStoreName = "A store not on your list yet";
export const guideOnly = "You are billed by your own provider; this is a guide only";
export const unreadableLine = "Your allowance could not be read just now, so sending is not stopped.";
export const neutralStops = ["Automated and marketing messages stop when the allowance is reached.", "Depending on your contract, other messages may stop too."];

const known = {
  Sms: { name: "Texting", unit: "texts", unitOne: "text", key: "sms.monthlyAllowance" },
  Email: { name: "Email", unit: "emails", unitOne: "email", key: "email.monthlyAllowance" },
} as const;

function channelWords(channel: string) {
  return channel === "Sms" || channel === "Email" ? known[channel] : undefined;
}

function capitalized(text: string): string {
  return text.charAt(0).toUpperCase() + text.slice(1);
}

/** What stops at the allowance, from `allowance.blockEssential` at the unit (store's own, then the group's, then "false"). */
function stopsLines(channel: "Sms" | "Email", blockEssential: boolean): string[] {
  if (channel === "Sms") {
    return blockEssential
      ? ["All texts stop when the allowance is reached, except STOP and HELP replies, which are still sent."]
      : ["Automated and marketing texts stop when the allowance is reached. Other texts, and STOP and HELP replies, are still sent."];
  }
  return blockEssential
    ? ["All emails stop when the allowance is reached."]
    : ["Automated and marketing emails stop when the allowance is reached. Other emails are still sent."];
}

function hasFigures(views: readonly UsageView[]): boolean {
  return views.some((v) => v.units > 0 || v.crossed80At !== null || v.crossed100At !== null);
}

function channelUsage(
  view: UsageView,
  index: number,
  unitName: string,
  rooftopId: string | null,
  entitlements: readonly EntitlementPeriod[] | undefined,
  now: Date,
): ChannelUsage {
  const words = channelWords(view.channel);
  const name = words?.name ?? view.channel;
  const unit = words?.unit ?? "messages";
  const { units, allowance, percent } = usageFigures(view);
  const count = `${formatNumber(units)} ${units === 1 ? (words?.unitOne ?? "message") : unit} sent this month`;
  const where = rooftopId === null ? "not tied to a store" : `at ${unitName}`;
  const base = {
    key: `${view.channel}|${String(index)}`,
    name,
    count,
    units,
    allowance: null,
    percent: undefined,
    allowanceText: undefined,
    barText: undefined,
    barLabel: `${capitalized(unit)} sent this month ${where}`,
    tone: "info" as const,
    marks: [],
  };
  const included = words === undefined || entitlements === undefined ? undefined : channelIncluded(view.channel, entitlements, rooftopId, now);
  if (included === false) {
    const line = rooftopId === null ? `${name} is not in your contract for messages not tied to a store.` : `${name} is not in your contract for this store.`;
    return { ...base, kind: "notIncluded", lines: [line] };
  }
  if (view.allowance === null && !view.unlimited) return { ...base, kind: "unreadable", lines: [unreadableLine] };
  if (allowance === null || percent === undefined) {
    if (included === undefined && words !== undefined) {
      return { ...base, kind: "noLimitOrNotIncluded", allowanceText: "No limit or not in your contract", lines: [] };
    }
    // The staff words for an allowance of 0; a channel the catalog does not know has no allowance definition, but the same words.
    const definition = words === undefined ? undefined : limitCatalog[words.key];
    return { ...base, kind: "noLimit", allowanceText: definition === undefined ? "No limit" : formatValue(definition, "0"), lines: [] };
  }

  const marks: string[] = [];
  if (percent >= 100) {
    marks.push(view.crossed100At !== null && formatDate(view.crossed100At) !== "" ? `Reached the allowance on ${formatDate(view.crossed100At)}` : "At the allowance");
  } else if (percent >= 80) {
    marks.push(view.crossed80At !== null && formatDate(view.crossed80At) !== "" ? `Warned at 80% on ${formatDate(view.crossed80At)}` : `At ${String(percent)}% of the allowance`);
  }
  let lines: string[];
  if (!view.blocksAtAllowance) lines = [guideOnly];
  else if (entitlements === undefined || words === undefined) lines = neutralStops;
  else lines = stopsLines(view.channel, valueAt(entitlements, "allowance.blockEssential", rooftopId, now.toISOString()) === "true");
  const tone = !view.blocksAtAllowance ? "info" : percent >= 100 ? "bad" : percent >= 80 ? "warn" : "info";
  return {
    ...base,
    kind: "allowance",
    allowance,
    percent,
    allowanceText: `${formatNumber(allowance)} ${unit}`,
    barText: `${formatNumber(units)} of ${formatNumber(allowance)} ${unit}, ${String(percent)}%`,
    tone,
    marks,
    lines,
  };
}

/**
 * Per unit, in the server's order (each store by name), the group's own entry first when it has figures, a store the overview does not
 * list last: each channel's figures, allowance, marks and what happens at the allowance.
 */
export function buildUsage(
  usage: readonly StoreUsage[],
  rooftops: AdminOverview["rooftops"],
  entitlements: readonly EntitlementPeriod[] | undefined,
  now: Date,
): UsageModel {
  const listed: UnitUsage[] = [];
  const unlisted: UnitUsage[] = [];
  let group: UnitUsage | undefined;
  usage.forEach((entry, index) => {
    const views = entry.usage;
    if (entry.rooftopId === null) {
      if (hasFigures(views)) {
        group = { key: "group", name: groupUnitName, rooftopId: null, channels: views.map((v, i) => channelUsage(v, i, groupUnitName, null, entitlements, now)) };
      }
      return;
    }
    const id = entry.rooftopId;
    const store = rooftops.find((r) => r.rooftopId.toLowerCase() === id.toLowerCase());
    const name = store?.name ?? unlistedStoreName;
    const unit = { key: `${id}|${String(index)}`, name, rooftopId: id, channels: views.map((v, i) => channelUsage(v, i, name, id, entitlements, now)) };
    (store === undefined ? unlisted : listed).push(unit);
  });
  const units = [...(group === undefined ? [] : [group]), ...listed, ...unlisted];
  const shownEntries = usage.filter((e) => e.rooftopId !== null || group !== undefined);
  const months = [...new Set(shownEntries.flatMap((e) => e.usage.map((v) => formatMonth(v.periodStart))).filter((m) => m !== ""))];
  const monthNote =
    months.length === 0
      ? undefined
      : months.length === 1
        ? `Figures are for ${months[0] ?? ""}. Each store's month follows that store's own time zone.`
        : `Figures are for each store's current month (${months.join(" or ")}), which follows that store's own time zone.`;
  return { units, monthNote, contractUnknown: entitlements === undefined };
}
