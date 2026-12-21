import { useQuery } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { readApi } from "../../../api/client";
import { ApiError, toApiError } from "../../../api/problem";
import { shouldRetryQuery } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useCrmArea } from "../area/useCrmArea";
import { crmKeys } from "../crmKeys";
import type { CrmDashboard } from "../crmTypes";
import type { DashboardRange } from "./dashboardRange";

/** How long an answer counts as fresh: focus and returns within it read nothing (the dashboard is the store's heaviest read). */
export const dashboardStaleMs = 5 * 60_000;

export interface DashboardAnswer {
  figures: CrmDashboard;
  /** When it was read, on the area's clock (said as "Figures as of 8:00 AM"). */
  readAt: string;
}

/**
 * The store dashboard (`GET /api/crm/dashboard`, design 5.2 screen 10) for the selected store and days; `range` undefined reads nothing
 * (a store with no time zone). Kept fresh 5 minutes, read again on focus after that and on Refresh or Try again; no push marks it stale
 * (pushes come every few seconds at a busy store). A 500 or a 503 is not retried: each try is the same heavy read. A 500 or 404 reads
 * `/api/me` again once per store, so a store that lost its time zone (the server answers a bare 500 for it) or a person who lost
 * `report.read` there is followed by the page and its guard.
 */
export function useDashboard(range: DashboardRange | undefined) {
  const { store, now } = useCrmArea();
  const auth = useAuth();
  const storeId = store.rooftopId;
  const query = useQuery({
    queryKey: crmKeys.dashboard(storeId, range?.from ?? "", range?.to ?? ""),
    queryFn: async ({ signal }): Promise<DashboardAnswer> => {
      const params = { query: { rooftopId: storeId, from: range?.from ?? "", to: range?.to ?? "" } };
      const { data, error, response } = await readApi.GET("/api/crm/dashboard", { params, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return { figures: data, readAt: now().toISOString() };
    },
    enabled: range !== undefined,
    staleTime: dashboardStaleMs,
    // Task 16 review m1: a failed read has no data and so is always stale; only figures on screen are read again on focus.
    refetchOnWindowFocus: (q) => q.state.data !== undefined,
    retry: (failures, error) => !(error instanceof ApiError && (error.status === 500 || error.status === 503)) && shouldRetryQuery(failures, error),
  });

  const recheckedFor = useRef<string | undefined>(undefined);
  const error = query.error;
  useEffect(() => {
    const worth = error instanceof ApiError && (error.status === 500 || error.status === 404 || error.status === 403);
    if (!worth || recheckedFor.current === storeId) return;
    recheckedFor.current = storeId;
    void auth.refresh();
  }, [error, auth, storeId]);

  return query;
}
