import { useCallback, useMemo, useState } from "react";
import { settledBy, type Attempt } from "./walkInRules";

/**
 * The tries to log a walk-in at one store whose outcome nobody could tell. The page keeps them, not the dialog, so closing the dialog and
 * opening it again does not forget that the customer may be logged already. They end when a walk-in for that customer goes through, and
 * with the page, so keep them in something made again for another store or person. In memory only.
 */
export function useWalkInTries() {
  const [list, setList] = useState<readonly Attempt[]>([]);
  const add = useCallback((attempt: Attempt) => {
    setList((current) => [...current, attempt]);
  }, []);
  const settle = useCallback((saved: Parameters<typeof settledBy>[1]) => {
    setList((current) => settledBy(current, saved));
  }, []);
  return useMemo(() => ({ list, add, settle }), [list, add, settle]);
}

export type WalkInTries = ReturnType<typeof useWalkInTries>;
