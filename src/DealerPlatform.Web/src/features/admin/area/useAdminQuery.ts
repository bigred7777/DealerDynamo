import { useQuery, useQueryClient, type UseQueryOptions, type UseQueryResult } from "@tanstack/react-query";
import { useMemo } from "react";
import { readApi, type ClientPaths } from "../../../api/client";
import { impersonationHeaders, ImpersonationHeaderError, type ImpersonatedOperation } from "../../../api/impersonation";
import { toApiError } from "../../../api/problem";
import { shouldRetryQuery } from "../../../api/queryClient";
import { useAdminArea } from "./AdminAreaContext";
import { adminKey, adminPrefix, AdminAreaLeftError, isRunCurrent, noteRun } from "./adminKeys";
import { sessionEndReasonOf } from "./sessionEnd";

/** The area's reads: the allow-list's GET operations (the eight admin reads and the settings list). */
export type AdminReadPath = Extract<ImpersonatedOperation, { method: "GET" }>["path"];
type ReadOperation<P extends AdminReadPath> = NonNullable<ClientPaths[P]["get"]>;
/** A read's parameters as a screen gives them: everything but the headers, which the hook adds. */
export type AdminReadParams<P extends AdminReadPath> = Omit<ReadOperation<P>["parameters"], "header">;
/** A read's 200 body. */
export type AdminReadData<P extends AdminReadPath> = ReadOperation<P>["responses"][200]["content"]["application/json"];

/** The only query options a screen may give; nothing else is copied (see `useAdminQuery`). */
type PermittedOption = "select" | "enabled" | "gcTime" | "meta" | "notifyOnChangeProps" | "structuralSharing";
export type AdminQueryOptions<TData, TSelected = TData> = Pick<UseQueryOptions<TData, Error, TSelected>, PermittedOption>;

/**
 * Owned options that have no value of their own here, set to undefined explicitly: TanStack Query spreads the client's defaults,
 * then `setQueryDefaults`, then these options, so an explicit undefined is what keeps a default from filling them. Typed as
 * `object` because `exactOptionalPropertyTypes` refuses an explicit undefined in the options type.
 */
const clearedOptions: object = {
  queryHash: undefined,
  queryKeyHashFn: undefined,
  placeholderData: undefined,
  initialData: undefined,
  initialDataUpdatedAt: undefined,
  persister: undefined,
  select: undefined,
  gcTime: undefined,
  meta: undefined,
  notifyOnChangeProps: undefined,
  retryDelay: undefined,
  behavior: undefined,
  // Not cleared but fixed: a default of true would start fetches during render.
  experimental_prefetchInRender: false,
};

/** Dealer mode: as the staff console's reads. */
const dealerStaleTime = 30_000;
/** View-as mode: five minutes, no refetch on focus or reconnect (Global Constraints). */
const viewAsStaleTime = 5 * 60_000;

/**
 * The area's retry policy: never a refusal that ends the session (an explicit check, whatever the general policy says), never a
 * result of an area that was left, never a header refusal; otherwise the app's (`shouldRetryQuery`: 5xx and network, twice).
 */
export function adminQueryRetry(failureCount: number, error: unknown): boolean {
  if (sessionEndReasonOf(error) !== undefined || error instanceof AdminAreaLeftError || error instanceof ImpersonationHeaderError) {
    return false;
  }
  return shouldRetryQuery(failureCount, error);
}

/**
 * The retry policy for a mode. View-as mode never retries: every attempt is an audited request on the server, so one failed read
 * would leave three audit rows; the page's own "Try again" is the retry there. Dealer mode: `adminQueryRetry`.
 */
export function adminRetryFor(mode: "dealer" | "viewAs"): false | typeof adminQueryRetry {
  return mode === "viewAs" ? false : adminQueryRetry;
}

/**
 * Reads `path` for the area the screen is in, through `readApi`.
 * - Key `adminKey(area, path, params)`: each dealer, session and mode has its own.
 * - View-as mode adds the two impersonation headers (every read here is on the allow-list), and reads at most once per five
 *   minutes, never on focus, reconnect or a timer. Dealer mode: 30 seconds, refetch on focus as the app does, no timer.
 * - The hook owns every option but the permitted ones (`AdminQueryOptions`), and sets each owned one explicitly in both modes, so neither an options
 *   object with more keys (only literals get TypeScript's excess-property check) nor `queryClient.setQueryDefaults` can bring back
 *   placeholder data, another key hash, polling, a different freshness or retries.
 * - A refusal throws an `ApiError`; one carrying a session end reason calls the area's `onSessionLost` and is never retried. In view-as
 *   mode nothing is retried automatically (`adminRetryFor`).
 * - An answer for an area that is no longer the one on screen, or whose data was removed meanwhile, is dropped (`AdminAreaLeftError`).
 * - `params` carrying headers is refused (`ImpersonationHeaderError`): the headers are the hook's.
 */
export function useAdminQuery<P extends AdminReadPath, TSelected = AdminReadData<P>>(
  path: P,
  params: AdminReadParams<P>,
  options: AdminQueryOptions<AdminReadData<P>, TSelected> = {},
): UseQueryResult<TSelected> {
  const area = useAdminArea();
  const queryClient = useQueryClient();
  const { mode, tenantId, sessionId } = area;
  const prefix = useMemo(() => adminPrefix({ mode, tenantId, sessionId }), [mode, tenantId, sessionId]);
  const viewAs = mode === "viewAs";
  // The one widening in this file. openapi-fetch's typed `GET` resolves its parameter and result types from a literal path; called
  // with `P`, a type parameter, those conditional types do not resolve. This view of the same function takes `P` and returns the
  // body as `AdminReadData<P>`, the 200 body the generated types give for that path. The request sent is the same one.
  const get = readApi.GET as unknown as (
    url: P,
    init: { params: object; signal: AbortSignal },
  ) => Promise<{ data?: AdminReadData<P>; error?: unknown; response: Response }>;
  const retryDelay = queryClient.getDefaultOptions().queries?.retryDelay;
  return useQuery<AdminReadData<P>, Error, TSelected>({
    ...clearedOptions,
    ...(options.select === undefined ? {} : { select: options.select }),
    ...(options.gcTime === undefined ? {} : { gcTime: options.gcTime }),
    ...(options.meta === undefined ? {} : { meta: options.meta }),
    ...(options.notifyOnChangeProps === undefined ? {} : { notifyOnChangeProps: options.notifyOnChangeProps }),
    enabled: options.enabled ?? true,
    structuralSharing: options.structuralSharing ?? true,
    queryKey: adminKey(area, path, params),
    queryFn: async ({ signal }) => {
      if ("header" in params) {
        throw new ImpersonationHeaderError();
      }
      const note = noteRun(queryClient, prefix);
      const header = area.mode === "viewAs" ? { header: impersonationHeaders(area.tenantId, area.sessionId) } : {};
      const { data, error, response } = await get(path, { params: { ...params, ...header }, signal });
      if (!isRunCurrent(queryClient, note, prefix)) {
        throw new AdminAreaLeftError();
      }
      if (data === undefined || !response.ok) {
        const refusal = toApiError(response, error);
        const reason = sessionEndReasonOf(refusal);
        if (reason !== undefined) {
          area.onSessionLost(reason);
        }
        throw refusal;
      }
      return data;
    },
    staleTime: viewAs ? viewAsStaleTime : dealerStaleTime,
    retry: adminRetryFor(mode),
    ...(retryDelay === undefined ? {} : { retryDelay }),
    retryOnMount: true,
    networkMode: "online",
    throwOnError: false,
    refetchInterval: false,
    refetchIntervalInBackground: false,
    refetchOnMount: true,
    refetchOnWindowFocus: !viewAs,
    refetchOnReconnect: !viewAs,
    subscribed: true,
  });
}
