import { hashKey, useIsMutating, type MutationFilters, type QueryClient } from "@tanstack/react-query";
import { crmKeys } from "../crmKeys";

/** Every save of the Showroom at a store: its queue's changes, and what is done to its visits (logged, ended, told, handed over). */
function savesAt(storeId: string): MutationFilters {
  const prefixes = [crmKeys.upQueue(storeId), crmKeys.openVisits(storeId)].map((key) => ({ length: key.length, hash: hashKey(key) }));
  return {
    status: "pending",
    predicate: ({ options: { mutationKey } }) => mutationKey !== undefined && prefixes.some(({ length, hash }) => hashKey(mutationKey.slice(0, length)) === hash),
  };
}

/** Whether a save is running at the store now. One at a time: each of them changes who is next up, which the others show and rest on. */
export function isSavingAt(queryClient: QueryClient, storeId: string): boolean {
  return queryClient.isMutating(savesAt(storeId)) > 0;
}

/** The same for what is on screen: also a save from before the person went to another store or page and came back. */
export function useSavingAt(storeId: string): boolean {
  return useIsMutating(savesAt(storeId)) > 0;
}
