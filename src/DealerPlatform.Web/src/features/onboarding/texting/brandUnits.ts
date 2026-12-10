import type { Connection, UnitView } from "../types";

/**
 * Whether the server would undo a store's own registration now (`OnboardingService.RevertBrandUnitAsync`): its brand step neither
 * done, running nor waiting, no step naming something created at Twilio or running with an unknown outcome there, and no Twilio connection of the store's that is not switched
 * off. The server decides; this only avoids offering what it would refuse.
 */
export function canRevert(unit: UnitView | undefined, connections: readonly Connection[], storeId: string): boolean {
  if (unit === undefined) return false;
  const brand = unit.steps.find((s) => s.step === "brand");
  if (brand !== undefined && (brand.status === "Done" || brand.status === "InProgress" || brand.status === "WaitingOnProvider")) return false;
  if (unit.steps.some((s) => s.providerRef !== null)) return false;
  // An action whose outcome at Twilio is not known may have created something there.
  if (unit.steps.some((s) => s.status === "InProgress" && s.lastError === "provider-outcome-unknown")) return false;
  return !connections.some((c) => c.provider === "Twilio" && c.channel === "Sms" && c.rooftopId === storeId && c.status !== "Disabled");
}

/** The version `revertBrandUnit` checks: the unit's business-profile step's, else its first written step's; null when it has none. */
export function revertVersion(unit: UnitView | undefined): string | null {
  if (unit === undefined) return null;
  return unit.steps.find((s) => s.step === "business-profile" && s.rowVersion !== null)?.rowVersion ?? unit.steps.find((s) => s.rowVersion !== null)?.rowVersion ?? null;
}

