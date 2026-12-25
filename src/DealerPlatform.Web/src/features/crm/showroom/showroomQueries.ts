import { useQuery, type Query, type QueryKey } from "@tanstack/react-query";
import { useCallback, useEffect, useRef } from "react";
import { readApi } from "../../../api/client";
import { ApiError, problemType, toApiError } from "../../../api/problem";
import { shouldRetryQuery } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { crmKeys } from "../crmKeys";
import { storeDayRange } from "../crmTime";
import { mayBeAccessChange } from "../crmProblems";
import type { AppointmentItem, BoardVisit, OpenVisits, UpQueueEntry } from "../crmTypes";

/**
 * How often a list on screen is read again when nothing else read it (each read starts the minute again). Pushes (`useCrmLive`) bring
 * changes sooner, but none is sent when a person is disabled or loses a role, so who can take customers is only as fresh as the last
 * read (the server itself keeps permissions for a minute); a push can be lost; and a change under way cancels a read that a push began.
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

/** One of the page's reads, for its access check. */
export type PagePart = "queue" | "open" | "day";

/** Told how a part's read stands whenever that changes: refused (`error`), or answered (`answered`). */
export type OnRead = (part: PagePart, error: unknown, answered: boolean) => void;

/**
 * One access check for all the page's reads: the first failure that may mean the person's stores or permissions changed (403, 404), or
 * that the store lost its time zone, reads `/api/me` again, so the page's guard can act on it. (`refresh` does not join calls: a check
 * per read would send one each.) While refusals go on there is no second check, however long; once every refused part has been read
 * again, the next refusal is checked anew. The two reasons are counted apart: a list with no time zone hides no later loss of access.
 */
export function useAccessCheck(): OnRead {
  const auth = useAuth();
  const refused = useRef({ access: new Set<PagePart>(), zone: new Set<PagePart>() });
  return useCallback(
    (part, error, answered) => {
      const { access, zone } = refused.current;
      if (answered) {
        access.delete(part);
        zone.delete(part);
        return;
      }
      const parts = mayBeAccessChange(error) ? access : isNoTimeZone(error) ? zone : undefined;
      if (parts === undefined) return;
      const first = parts.size === 0;
      parts.add(part);
      if (first) void auth.refresh();
    },
    [auth],
  );
}

function useReadReport(part: PagePart, { error, isSuccess }: { error: unknown; isSuccess: boolean }, onRead: OnRead | undefined): void {
  useEffect(() => {
    onRead?.(part, error, isSuccess);
  }, [part, error, isSuccess, onRead]);
}

const retryRead = (failures: number, error: unknown) => !isNamesOutage(error) && shouldRetryQuery(failures, error);

/**
 * How the page's reads stay fresh: again when the window regains focus and (`polled`) every minute while the tab is visible, but only once
 * there is an answer on screen: a failed first read waits for Try again. A key outage is not retried by itself.
 */
const kept = <T>(polled = true) => ({
  refetchOnWindowFocus: (q: Query<T>) => q.state.data !== undefined,
  refetchInterval: (q: Query<T>) => (polled && q.state.data !== undefined ? showroomPollMs : (false as const)),
  retry: retryRead,
});

/** The store's up queue (`getUpQueue`, `lead.read` there), in order. */
export function useUpQueue(storeId: string, onRead?: OnRead) {
  const query = useQuery({
    queryKey: crmKeys.upQueue(storeId),
    queryFn: async ({ signal }): Promise<UpQueueEntry[]> => {
      const { data, error, response } = await readApi.GET("/api/showroom/{rooftop}/up-queue", { params: { path: { rooftop: storeId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    ...kept<UpQueueEntry[]>(),
  });
  useReadReport("queue", query, onRead);
  return query;
}

export type UpQueueQuery = ReturnType<typeof useUpQueue>;

/** The read of a store's open visits, for a query on screen and for one read outside any (`useCrmLive` after a reconnect). */
export function openVisitsRead(storeId: string) {
  return {
    queryKey: crmKeys.openVisits(storeId) as QueryKey,
    queryFn: async ({ signal }: { signal: AbortSignal }): Promise<OpenVisits> => {
      const { data, error, response } = await readApi.GET("/api/showroom/{rooftop}/open-visits", { params: { path: { rooftop: storeId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    retry: retryRead,
  };
}

/**
 * Every visit at the store that has not ended (`getOpenShowroomVisits`, `lead.read` there), whatever day it began, oldest first. Needs no time zone.
 * `polled` false: not read by the minute, for pages that only ask whether one customer is among them.
 */
export function useOpenVisits(storeId: string, onRead?: OnRead, polled = true) {
  const query = useQuery({ ...openVisitsRead(storeId), ...kept<OpenVisits>(polled) });
  useReadReport("open", query, onRead);
  return query;
}

/** The open visits as something else on the page last read them, kept up with it; reads nothing itself. Undefined: not read yet. */
export function useKnownOpenVisits(storeId: string): OpenVisits | undefined {
  return useQuery({ ...openVisitsRead(storeId), enabled: false }).data;
}

export type OpenVisitsQuery = ReturnType<typeof useOpenVisits>;

/**
 * The visits that ARRIVED at the store on its day `day` ("yyyy-MM-dd"), ended or not, newest first (`getShowroomBoard`, `lead.read`
 * there). `day` undefined (a store with no time zone) reads nothing. `today` says whether it is still filling up, and so polled.
 */
export function useShowroomBoard(storeId: string, day: string | undefined, today: boolean, onRead?: OnRead) {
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
  useReadReport("day", query, onRead);
  return query;
}

/**
 * One customer's appointments at a store on its day `today` (`listAppointments`, `lead.read` there), of every type and status, for the
 * walk-in dialog's hint. Read once a customer is chosen, never while someone types. `zone` undefined (a store with no time zone, whose
 * today nobody knows) reads nothing. Tried twice at most: the dialog waits for it.
 */
export function useTodaysAppointments(storeId: string, customerId: string | undefined, zone: string | undefined, today: string) {
  const range = zone === undefined ? undefined : storeDayRange(today, zone);
  const query = { rooftopId: storeId, customerId: customerId ?? "", from: range?.from ?? "", to: range?.to ?? "", page: 1, pageSize: 100 };
  return useQuery({
    queryKey: crmKeys.appointments({ list: "walkIn", ...query }),
    queryFn: async ({ signal }): Promise<AppointmentItem[]> => {
      const { data, error, response } = await readApi.GET("/api/appointments", { params: { query }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data.items;
    },
    enabled: customerId !== undefined && range !== undefined,
    retry: (failures, error) => failures < 1 && shouldRetryQuery(failures, error),
  });
}
