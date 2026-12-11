import type { components } from "../../../api/schema";
import { formatPeriodDate } from "../../../app/dates";
import {
  buildLimitTables,
  formatValue,
  periodState,
  scheduledChanges,
  scheduledChangeText,
  valueAt,
  type LimitRow,
  type LimitTables,
  type PeriodState,
  type Store,
} from "../../limits/limitRows";
import type { AdminOverview } from "../area/useAdminOverview";
import { accountModeText, channelName } from "../overviewWords";

/**
 * The dealer's contract limits, built with the staff console's own model (`limitRows`, `limitCatalog`) so both sides group and word
 * the same facts the same way. The area's periods come without a state: it is worked out from the injected clock (`periodState`, the
 * server's rule). The two account rows are the exception: whose account a channel uses is decided by the provider connection, else the
 * contract (design section 12), and the overview says which; they are worded in the dealer's voice (`accountModeText`).
 */

export type AdminEntitlement = components["schemas"]["AdminEntitlementView"];
type Channel = AdminOverview["channels"][number];
export type DealerPeriod = AdminEntitlement & { state: PeriodState };
export type DealerLimitRow = LimitRow<DealerPeriod>;

export interface DealerLimits {
  tables: LimitTables<DealerPeriod>;
  /** The scheduled changes in words, soonest first. */
  scheduled: { id: string; text: string }[];
}

/** The overview's stores as the staff model takes them. */
export function storesOf(rooftops: AdminOverview["rooftops"]): Store[] {
  return rooftops.map((r) => ({ id: r.rooftopId, name: r.name }));
}

/** The account mode of a channel: the overview's, else what the contract value says. */
function accountMode(channel: "Sms" | "Email", contractValue: string, channels: readonly Channel[]): Channel["accountMode"] {
  return channels.find((c) => c.channel === channel)?.accountMode ?? (contractValue === "true" ? "DealerOwned" : "Managed");
}

export function buildDealerLimits(entitlements: readonly AdminEntitlement[], stores: readonly Store[], now: Date): DealerLimits {
  const periods: DealerPeriod[] = entitlements.map((e) => ({ ...e, state: periodState(e, now) }));
  const tables = buildLimitTables(periods, stores, []);
  const scheduled = scheduledChanges(periods).map((period, index) => {
    const account = limitAccount(period.key);
    const id = `${period.key}|${period.rooftopId ?? "group"}|${period.effectiveFrom}|${String(index)}`;
    if (account === undefined) return { id, text: scheduledChangeText(period, stores) };
    const mode = period.value === "true" ? "DealerOwned" : "Managed";
    const what = mode === "DealerOwned" ? "uses your own account" : "is managed by DealerDynamo";
    const until = period.effectiveTo === null ? "" : `, until ${formatPeriodDate(period.effectiveTo)}`;
    return { id, text: `From ${formatPeriodDate(period.effectiveFrom)}${until}, ${channelName(account).toLowerCase()} ${what}.` };
  });
  return { tables, scheduled };
}

function limitAccount(key: string): "Sms" | "Email" | undefined {
  return key === "sms.dealerOwnedAccount" ? "Sms" : key === "email.dealerOwnedAccount" ? "Email" : undefined;
}

/** A row's value in words: the staff words (`formatValue`), except whose account a channel uses (the overview, in the dealer's voice). */
export function rowValue(row: DealerLimitRow, channels: readonly Channel[]): string {
  const account = row.definition?.account;
  if (account !== undefined) return accountModeText(accountMode(account, row.value, channels));
  return formatValue(row.definition, row.value);
}

/** Since when the row's value applies: "1 Mar 2026", "1 Mar 2026 to 1 Jan 2027", "Default", or "Not set" for an unknown key. */
export function rowInEffect(row: DealerLimitRow, channels: readonly Channel[]): string {
  const account = row.definition?.account;
  if (account !== undefined) {
    const contract = row.value === "true" ? "DealerOwned" : "Managed";
    if (accountMode(account, row.value, channels) !== contract) return "Decided by your provider connection";
  }
  if (row.period === undefined) return row.definition === undefined ? "Not set" : "Default";
  const from = formatPeriodDate(row.period.effectiveFrom);
  return row.period.effectiveTo === null ? from : `${from} to ${formatPeriodDate(row.period.effectiveTo)}`;
}

/** Whether third-party lead consent is off right now for the whole group and every store (so the approved sources have no effect). */
export function thirdPartyConsentOff(entitlements: readonly AdminEntitlement[], stores: readonly Store[], now: Date): boolean {
  const at = now.toISOString();
  const key = "sms.allowThirdPartyLeadConsent";
  return valueAt(entitlements, key, null, at) !== "true" && stores.every((s) => valueAt(entitlements, key, s.id, at) !== "true");
}
