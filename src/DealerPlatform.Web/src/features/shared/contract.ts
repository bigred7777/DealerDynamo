import { valueAt, type EntitlementPeriod } from "../limits/limitRows";

/** The two messaging channels, as the server names them. */
export type ContractChannel = "Sms" | "Email";

/**
 * Whether `channel` is in the dealer's contract at `rooftopId` (null: the whole group) at `now`: `sms.included` / `email.included`,
 * the store's own period, then the group's, then the default (`false`), as the server resolves it. Shared by the staff wizard and the
 * dealer area (either list of periods: staff `Entitlement` or `AdminEntitlementView`).
 */
export function channelIncluded(channel: ContractChannel, entitlements: readonly EntitlementPeriod[], rooftopId: string | null, now: Date): boolean {
  return valueAt(entitlements, channel === "Sms" ? "sms.included" : "email.included", rooftopId, now.toISOString()) === "true";
}

/** Whether `channel` is in the contract anywhere: for the whole group or for at least one of `storeIds` (the staff wizard's rule). */
export function channelIncludedAnywhere(
  channel: ContractChannel,
  entitlements: readonly EntitlementPeriod[],
  storeIds: readonly string[],
  now: Date,
): boolean {
  return channelIncluded(channel, entitlements, null, now) || storeIds.some((id) => channelIncluded(channel, entitlements, id, now));
}
