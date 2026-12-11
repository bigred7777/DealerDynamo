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

export const unlistedStoreName = "A store not on your list yet";

/** A store's name, or the area's words for a store the overview does not list. */
function storeName(rooftopId: string, stores: readonly Store[]): string {
  return stores.find((s) => s.id.toLowerCase() === rooftopId.toLowerCase())?.name ?? unlistedStoreName;
}

/** The staff model's rows with the area's words for a store the overview does not list, those rows last among their key's. */
function withUnlistedLast(rows: DealerLimitRow[], stores: readonly Store[]): DealerLimitRow[] {
  const listed = (row: DealerLimitRow) => row.rooftopId === null || stores.some((s) => s.id.toLowerCase() === row.rooftopId?.toLowerCase());
  const firstOfKey = new Map<string, number>();
  rows.forEach((row, index) => {
    if (!firstOfKey.has(row.key)) firstOfKey.set(row.key, index);
  });
  return rows
    .map((row, index) => ({ row: listed(row) ? row : { ...row, appliesTo: unlistedStoreName }, index, unlisted: listed(row) ? 0 : 1 }))
    .sort((a, b) => (firstOfKey.get(a.row.key) ?? 0) - (firstOfKey.get(b.row.key) ?? 0) || a.unlisted - b.unlisted || a.index - b.index)
    .map((x) => x.row);
}

export function buildDealerLimits(entitlements: readonly AdminEntitlement[], stores: readonly Store[], now: Date): DealerLimits {
  const periods: DealerPeriod[] = entitlements.map((e) => ({ ...e, state: periodState(e, now) }));
  const staff = buildLimitTables(periods, stores, []);
  const tables: LimitTables<DealerPeriod> = {
    texting: withUnlistedLast(staff.texting, stores),
    email: withUnlistedLast(staff.email, stores),
    allowance: withUnlistedLast(staff.allowance, stores),
    other: withUnlistedLast(staff.other, stores),
  };
  // One date rule for every line: a start at midnight UTC by its UTC date, any other instant by the viewer's local date.
  const scheduled = scheduledChanges(periods).map((period, index) => {
    const account = limitAccount(period.key);
    const id = `${period.key}|${period.rooftopId ?? "group"}|${period.effectiveFrom}|${String(index)}`;
    if (account === undefined) return { id, text: scheduledChangeText(period, stores, formatPeriodDate, (id, list) => {
      const name = storeName(id, list);
      return name === unlistedStoreName ? "a store not on your list yet" : name;
    }) };
    // A contract change only: the provider connection, once there is one, decides whose account is used.
    const to = period.value === "true" ? "your own account" : "an account managed by DealerDynamo";
    const until = period.effectiveTo === null ? "" : `, until ${formatPeriodDate(period.effectiveTo)}`;
    return { id, text: `Your contract changes ${channelName(account).toLowerCase()} to ${to} on ${formatPeriodDate(period.effectiveFrom)}${until}.` };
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
    if (accountMode(account, row.value, channels) !== contract) return "Set by your provider connection, not your contract";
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
