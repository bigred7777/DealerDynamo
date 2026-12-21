import { useQuery } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { readApi } from "../../../api/client";
import { toApiError } from "../../../api/problem";
import { useAuth } from "../../../app/useAuth";
import { useCrmArea } from "../area/useCrmArea";
import { crmKeys } from "../crmKeys";
import { mayBeAccessChange } from "../crmProblems";

/** How long a My day answer counts as fresh: focus and remounts within it read nothing (the store's waiting list is a heavy read). */
export const myDayStaleMs = 30_000;

/**
 * My day at the selected store (`GET /api/crm/my-day`, design 5.2 screen 1). One read per store, kept fresh for 30 seconds; read again
 * when the window regains focus after that, or on "Try again". Pushes mark it stale through the area's coalescing queue (`useCrmLive`),
 * which reads it only while it is on screen. A refusal that may mean the person's stores or permissions changed (403, 404) re-reads `/api/me` once per store, so the guard
 * and the store check can act on it.
 */
export function useMyDay() {
  const { store, can } = useCrmArea();
  const auth = useAuth();
  const storeId = store.rooftopId;
  const query = useQuery({
    queryKey: crmKeys.myDay(storeId),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/api/crm/my-day", { params: { query: { rooftopId: storeId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    enabled: can("lead.read"),
    staleTime: myDayStaleMs,
    // Final review B Minor 6: a failed read has no data and so is always stale; only a day on screen is read again on focus.
    refetchOnWindowFocus: (q) => q.state.data !== undefined,
  });

  // Once per store (final review B Minor 6): a refusal at another store may mean something else changed there.
  const recheckedFor = useRef<string | undefined>(undefined);
  const refusal = query.error;
  useEffect(() => {
    if (recheckedFor.current === storeId || !mayBeAccessChange(refusal)) return;
    recheckedFor.current = storeId;
    void auth.refresh();
  }, [refusal, auth, storeId]);

  return query;
}
