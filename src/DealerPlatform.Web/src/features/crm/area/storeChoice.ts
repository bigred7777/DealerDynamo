import type { MeResponse } from "../../../app/authContext";
import { crmStores, defaultStore } from "../../../app/crmAccess";
import type { MeRooftop } from "../crmTypes";

/**
 * The store a person chose in the CRM area (design 5.1: "kept for the session"). Kept in this tab's `sessionStorage` under
 * `dd.crm.store.<userId>`, as the store's id and nothing else: no name, nothing about a customer. It survives a reload and goes with
 * the tab. It is only ever a suggestion: `chooseStore` checks it against the stores `/api/me` lists now, and the area forgets it on
 * sign-out. A browser that refuses storage simply keeps the choice in memory.
 */
const prefix = "dd.crm.store.";

const keyFor = (userId: string) => `${prefix}${userId.toLowerCase()}`;

function storage(): Storage | undefined {
  try {
    return globalThis.sessionStorage;
  } catch {
    return undefined;
  }
}

/** The kept store id for this user, if any. */
export function readStoreChoice(userId: string): string | undefined {
  try {
    return storage()?.getItem(keyFor(userId)) ?? undefined;
  } catch {
    return undefined;
  }
}

/** Keeps `storeId` as this user's choice. */
export function writeStoreChoice(userId: string, storeId: string): void {
  try {
    storage()?.setItem(keyFor(userId), storeId);
  } catch {
    // Storage full or refused: the choice lasts as long as the page.
  }
}

/** Forgets this user's choice (sign-out). */
export function forgetStoreChoice(userId: string): void {
  try {
    storage()?.removeItem(keyFor(userId));
  } catch {
    // Nothing kept.
  }
}

/**
 * The store to work in: `wanted` (a kept or just chosen id) when it is one of the person's CRM stores now, else `defaultStore(me)`.
 * Undefined only for a person with no CRM store (the guard has sent them away by then).
 */
export function chooseStore(me: MeResponse, wanted: string | undefined): MeRooftop | undefined {
  const stores = crmStores(me);
  const kept = wanted === undefined ? undefined : stores.find((store) => store.rooftopId.toLowerCase() === wanted.toLowerCase());
  return kept ?? defaultStore(me);
}
