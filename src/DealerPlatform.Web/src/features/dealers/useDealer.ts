import { useQuery } from "@tanstack/react-query";
import { useOutletContext, useParams } from "react-router";
import { readApi } from "../../api/client";
import { toApiError } from "../../api/problem";
import type { components } from "../../api/schema";

export type TenantDetail = components["schemas"]["OpsTenantDetail"];
export type Rooftop = components["schemas"]["OpsRooftopView"];

/** The query key of one dealer (`GET /ops/tenants/{tenantId}`). Under `["tenants"]`, so invalidating that refreshes it too. */
export const dealerKey = (tenantId: string) => ["tenants", "detail", tenantId.toLowerCase()] as const;

const noRooftops: Rooftop[] = [];

/**
 * One dealer, read once and shared by the dealer page's header (`DealerLayout`) and all its tabs: they call this with the same id
 * and get the same cached query, so switching tabs does not ask again (fresh for 30 seconds; a status change invalidates it).
 *
 * - `tenant`: the dealer, or undefined until it has loaded (or when it failed). `DealerLayout` renders the tab pages only once it
 *   is defined, so inside a tab page it is always there: a tab page writes `if (tenant === undefined) return null;` for the types.
 * - `rooftops`: the dealer's stores (`[]` until loaded), ordered by name, each `{ id, name, timeZone }`.
 * - `isClosed`: the dealer is Closed. Every tab is then read-only (no saving, no editing controls), because closing is final.
 * - `isActive`: Trial or Active, the statuses in which the dealer is live (sending, leads processed).
 * - `result`: the query itself (`isPending`, `error`, `refetch`), for the layout's loading and error states.
 *
 * Failures are `ApiError` (404 for an unknown dealer, 403, 5xx) or `NetworkError`; the app's query client retries only 5xx and
 * network failures.
 */
export function useDealer(tenantId: string) {
  const result = useQuery({
    queryKey: dealerKey(tenantId),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    staleTime: 30_000,
  });
  const tenant = result.data;
  return {
    tenant,
    rooftops: tenant?.rooftops ?? noRooftops,
    isClosed: tenant?.status === "Closed",
    isActive: tenant?.status === "Trial" || tenant?.status === "Active",
    result,
  };
}

/** The `:tenantId` of the dealer page's address. Inside `DealerLayout`'s tab pages it is always a tenant id (a UUID). */
export function useDealerTenantId(): string {
  return useParams().tenantId ?? "";
}

/** What `DealerLayout` hands its tab pages besides the dealer. */
export interface DealerPageContext {
  /**
   * The viewer's local today, kept current past midnight (`useViewerToday`). Use it for anything that depends on the day (trial
   * ends, "expired"). Tests fix it through `<DealerLayout today={...} />`.
   */
  today: Date;
}

/** Inside a tab page of `DealerLayout`: `{ today }`. */
export function useDealerPage(): DealerPageContext {
  return useOutletContext<DealerPageContext>();
}
