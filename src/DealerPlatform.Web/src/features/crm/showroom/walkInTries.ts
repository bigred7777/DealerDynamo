import { useCallback, useMemo, useState } from "react";
import type { OpenVisits } from "../crmTypes";
import { afterShown, settledBy, type Attempt, type SavedWalkIn } from "./walkInRules";

const none: readonly Attempt[] = [];

/**
 * The tries to log a walk-in at the store `storeId` whose outcome nobody could tell. The page keeps them, not the dialog, so closing the
 * dialog and opening it again does not forget that the customer may be logged already; and it keeps each store's own, so an answer that
 * comes after the person went to another store is not lost. What this returns stays bound to its store. They end when a walk-in for that
 * customer goes through or the person was shown their visit, and with the page (which is made again for another person). In memory only.
 */
export function useWalkInTries(storeId: string) {
  const [byStore, setByStore] = useState<Readonly<Record<string, readonly Attempt[]>>>({});
  const key = storeId.toLowerCase();
  const list = byStore[key] ?? none;
  const change = useCallback(
    (next: (current: readonly Attempt[]) => readonly Attempt[]) => {
      setByStore((all) => ({ ...all, [key]: next(all[key] ?? none) }));
    },
    [key],
  );
  return useMemo(
    () => ({
      list,
      add: (attempt: Attempt) => {
        change((current) => [...current, attempt]);
      },
      settle: (saved: SavedWalkIn) => {
        change((current) => settledBy(current, saved));
      },
      /** The dialog closes after it named the visits `shown` (lower-cased ids) to the person. */
      shown: (open: OpenVisits | undefined, shown: ReadonlySet<string>) => {
        change((current) => afterShown(current, open, shown));
      },
    }),
    [list, change],
  );
}

export type WalkInTries = ReturnType<typeof useWalkInTries>;
