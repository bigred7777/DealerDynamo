import { useQuery } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { readApi } from "../../../api/client";
import { ApiError, problemType, toApiError } from "../../../api/problem";
import { shouldRetryQuery } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { crmKeys } from "../crmKeys";
import { mayBeAccessChange } from "../crmProblems";

/**
 * How often a queue on screen is read again. Nothing is pushed when a person is disabled or loses a role, so who can take customers is
 * only as fresh as the last read; the server itself keeps permissions for a minute.
 */
export const upQueuePollMs = 60_000;

/** Whether the names cannot be read because the key that protects them is away (503 `service-unavailable`): nothing was done. */
export function isNamesOutage(error: unknown): boolean {
  return error instanceof ApiError && error.status === 503 && error.type === problemType("service-unavailable");
}

/**
 * The store's up queue (`getUpQueue`, `lead.read` there), in order. Read again when the window regains focus and every minute while the
 * tab is visible, but only once there is a queue on screen: a failed first read waits for Try again. A key outage is not retried by
 * itself. A 403 or 404 reads `/api/me` again once per store, so the page's guard can act on it.
 */
export function useUpQueue(storeId: string) {
  const auth = useAuth();
  const query = useQuery({
    queryKey: crmKeys.upQueue(storeId),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/api/showroom/{rooftop}/up-queue", { params: { path: { rooftop: storeId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    refetchOnWindowFocus: (q) => q.state.data !== undefined,
    refetchInterval: (q) => (q.state.data !== undefined ? upQueuePollMs : false),
    retry: (failures, error) => !isNamesOutage(error) && shouldRetryQuery(failures, error),
  });

  const recheckedFor = useRef<string | undefined>(undefined);
  const refusal = query.error;
  useEffect(() => {
    if (recheckedFor.current === storeId || !mayBeAccessChange(refusal)) return;
    recheckedFor.current = storeId;
    void auth.refresh();
  }, [refusal, auth, storeId]);

  return query;
}

export type UpQueueQuery = ReturnType<typeof useUpQueue>;
