import type { MeResponse } from "../../../app/authContext";
import { crmStores, defaultStore } from "../../../app/crmAccess";
import type { MeRooftop } from "../crmTypes";

/**
 * The store to work in: `wanted` (a kept or just chosen id) when it is one of the person's CRM stores now, else `defaultStore(me)`.
 * Undefined only for a person with no CRM store (the guard has sent them away by then). Keeping the choice is `src/app/crmStoreChoice.ts`.
 */
export function chooseStore(me: MeResponse, wanted: string | undefined): MeRooftop | undefined {
  const stores = crmStores(me);
  const kept = wanted === undefined ? undefined : stores.find((store) => store.rooftopId.toLowerCase() === wanted.toLowerCase());
  return kept ?? defaultStore(me);
}
