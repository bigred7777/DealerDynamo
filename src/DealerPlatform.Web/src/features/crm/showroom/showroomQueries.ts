import { useQuery, type Query } from "@tanstack/react-query";
import { useCallback, useEffect, useRef } from "react";
import { readApi } from "../../../api/client";
import { ApiError, problemType, toApiError } from "../../../api/problem";
import { shouldRetryQuery } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { crmKeys } from "../crmKeys";
import { mayBeAccessChange } from "../crmProblems";
import type { BoardVisit, OpenVisits, UpQueueEntry } from "../crmTypes";

/**
 * How often a list on screen is read again. Nothing is pushed when a person is disabled or loses a role, so who can take customers is
 * only as fresh as the last read; the server itself keeps permissions for a minute.
 */
export const showroomPollMs = 60_000;

/** Whether the names cannot be read because the key that protects them is away (503 `service-unavailable`): nothing was done. */
export function isNamesOutage(error: unknown): boolean {
  return error instanceof ApiError && error.status === 503 && error.type === problemType("service-unavailable");
}

/** Whether the server says the store has no day to list (409 `no-time-zone`). */
export function isNoTimeZone(error: unknown): boolean {
  return error instanceof ApiError && error.status === 409 && error.type === problemType("no-time-zone");
}

/** Called with why a read failed (null while it has not). */
export type OnReadFailure = (error: unknown) => void;

/**
 * One access check for all the page's reads: the first failure that may mean the person's stores or permissions changed (403, 404), or
 * that the store lost its time zone, reads `/api/me` again, once for as long as the page shows the store, so the page's guard can act on
 * it. (`refresh` does not join calls: a check per read would send one each.)
 */
export function useAccessCheck(): OnReadFailure {
  const auth = useAuth();
  const checked = useRef(false);
  return useCallback(
    (error) => {
      if (checked.current || !(mayBeAccessChange(error) || isNoTimeZone(error))) return;
      checked.current = true;
      void auth.refresh();
    },
    [auth],
  );
}

function useFailure(error: unknown, onFailure: OnReadFailure | undefined): void {
  useEffect(() => {
    onFailure?.(error);
  }, [error, onFailure]);
}

/**
 * How the page's reads stay fresh: again when the window regains focus and (`polled`) every minute while the tab is visible, but only once
 * there is an answer on screen: a failed first read waits for Try again. A key outage is not retried by itself.
 */
const kept = <T>(polled = true) => ({
  refetchOnWindowFocus: (q: Query<T>) => q.state.data !== undefined,
  refetchInterval: (q: Query<T>) => (polled && q.state.data !== undefined ? showroomPollMs : (false as const)),
  retry: (failures: number, error: unknown) => !isNamesOutage(error) && shouldRetryQuery(failures, error),
});

/** The store's up queue (`getUpQueue`, `lead.read` there), in order. */
export function useUpQueue(storeId: string, onFailure?: OnReadFailure) {
  const query = useQuery({
    queryKey: crmKeys.upQueue(storeId),
    queryFn: async ({ signal }): Promise<UpQueueEntry[]> => {
      const { data, error, response } = await readApi.GET("/api/showroom/{rooftop}/up-queue", { params: { path: { rooftop: storeId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    ...kept<UpQueueEntry[]>(),
  });
  useFailure(query.error, onFailure);
  return query;
}

export type UpQueueQuery = ReturnType<typeof useUpQueue>;

/** Every visit at the store that has not ended (`getOpenShowroomVisits`, `lead.read` there), whatever day it began, oldest first. Needs no time zone. */
export function useOpenVisits(storeId: string, onFailure?: OnReadFailure) {
  const query = useQuery({
    queryKey: crmKeys.openVisits(storeId),
    queryFn: async ({ signal }): Promise<OpenVisits> => {
      const { data, error, response } = await readApi.GET("/api/showroom/{rooftop}/open-visits", { params: { path: { rooftop: storeId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    ...kept<OpenVisits>(),
  });
  useFailure(query.error, onFailure);
  return query;
}

export type OpenVisitsQuery = ReturnType<typeof useOpenVisits>;

/**
 * The visits that ARRIVED at the store on its day `day` ("yyyy-MM-dd"), ended or not, newest first (`getShowroomBoard`, `lead.read`
 * there). `day` undefined (a store with no time zone) reads nothing. `today` says whether it is still filling up, and so polled.
 */
export function useShowroomBoard(storeId: string, day: string | undefined, today: boolean, onFailure?: OnReadFailure) {
  const query = useQuery({
    queryKey: crmKeys.showroomBoard(storeId, day ?? ""),
    queryFn: async ({ signal }): Promise<BoardVisit[]> => {
      const params = { path: { rooftop: storeId }, query: { date: day ?? "" } };
      const { data, error, response } = await readApi.GET("/api/showroom/{rooftop}/board", { params, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    enabled: day !== undefined,
    ...kept<BoardVisit[]>(today),
  });
  useFailure(query.error, onFailure);
  return query;
}
