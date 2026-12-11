import { useQuery, type UseQueryOptions, type UseQueryResult } from "@tanstack/react-query";
import { readApi, type ClientPaths } from "../../../api/client";
import { impersonationHeaders, type ImpersonatedOperation } from "../../../api/impersonation";
import { toApiError } from "../../../api/problem";
import { useAdminArea } from "./AdminAreaContext";
import { adminFence, adminKey, adminPrefix, AdminAreaLeftError } from "./adminKeys";
import { sessionEndReasonOf } from "./sessionEnd";

/** The area's reads: the allow-list's GET operations (the eight admin reads and the settings list). */
export type AdminReadPath = Extract<ImpersonatedOperation, { method: "GET" }>["path"];
type ReadOperation<P extends AdminReadPath> = NonNullable<ClientPaths[P]["get"]>;
/** A read's parameters as a screen gives them: everything but the headers, which the hook adds. */
export type AdminReadParams<P extends AdminReadPath> = Omit<ReadOperation<P>["parameters"], "header">;
/** A read's 200 body. */
export type AdminReadData<P extends AdminReadPath> = ReadOperation<P>["responses"][200]["content"]["application/json"];

/**
 * The query options a screen may give. The key, the query function, freshness, refetching, polling and retries are the hook's: in
 * view-as mode every request writes an audit row on the server.
 */
export type AdminQueryOptions<TData, TSelected = TData> = Omit<
  UseQueryOptions<TData, Error, TSelected>,
  | "queryKey"
  | "queryFn"
  | "staleTime"
  | "refetchOnWindowFocus"
  | "refetchOnReconnect"
  | "refetchOnMount"
  | "refetchInterval"
  | "refetchIntervalInBackground"
  | "retry"
  | "retryDelay"
  | "networkMode"
  | "throwOnError"
>;

/** Dealer mode: as the staff console's reads. */
const dealerStaleTime = 30_000;
/** View-as mode: five minutes, no refetch on focus or reconnect, no polling (Global Constraints). */
const viewAsStaleTime = 5 * 60_000;

/**
 * Reads `path` for the area the screen is in, through `readApi`. In view-as mode it adds the two impersonation headers (every read
 * here is on the allow-list) and reads at most once per five minutes, never on focus, reconnect or a timer. The key is
 * `adminKey(area, path, params)`, so each dealer, session and mode has its own. A refusal throws an `ApiError`; one carrying a
 * session end reason (`sessionEndReasonOf`) also calls the area's `onSessionLost` and is never retried. An answer arriving after
 * this area's data was removed is dropped (`AdminAreaLeftError`).
 */
export function useAdminQuery<P extends AdminReadPath, TSelected = AdminReadData<P>>(
  path: P,
  params: AdminReadParams<P>,
  options: AdminQueryOptions<AdminReadData<P>, TSelected> = {},
): UseQueryResult<TSelected> {
  const area = useAdminArea();
  const viewAs = area.mode === "viewAs";
  // The one widening in this file. openapi-fetch's typed `GET` resolves its parameter and result types from a literal path; called
  // with `P`, a type parameter, those conditional types do not resolve. This view of the same function takes `P` and returns the
  // body as `AdminReadData<P>`, the 200 body the generated types give for that path. The request sent is the same one.
  const get = readApi.GET as unknown as (
    url: P,
    init: { params: object; signal: AbortSignal },
  ) => Promise<{ data?: AdminReadData<P>; error?: unknown; response: Response }>;
  return useQuery({
    ...options,
    queryKey: adminKey(area, path, params),
    queryFn: async ({ signal }) => {
      const prefix = adminPrefix(area);
      const fence = adminFence(prefix);
      const header = area.mode === "viewAs" ? { header: impersonationHeaders(area.tenantId, area.sessionId) } : {};
      const { data, error, response } = await get(path, { params: { ...params, ...header }, signal });
      if (adminFence(prefix) !== fence) {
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
    ...(viewAs ? { refetchOnWindowFocus: false, refetchOnReconnect: false, refetchInterval: false } : {}),
  });
}
