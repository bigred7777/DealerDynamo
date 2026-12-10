import { useQuery } from "@tanstack/react-query";
import { readApi } from "../../api/client";
import { toApiError } from "../../api/problem";
import { dealerKey } from "../dealers/useDealer";

/**
 * The query keys of the contract limits tab, under the dealer's key (`["tenants", "detail", id, "limits", ...]`), so a status
 * change (which invalidates `["tenants"]`) refreshes them too. After any write here, invalidate `limitsKey(id)`: entitlements,
 * usage, connections and approved lead sources are read again.
 */
export const limitsKey = (tenantId: string) => [...dealerKey(tenantId), "limits"] as const;
export const entitlementsKey = (tenantId: string) => [...limitsKey(tenantId), "entitlements"] as const;

/** `GET /ops/tenants/{tenantId}/entitlements`: every period, past, current and future. Also used to re-read before planning a save. */
export async function fetchEntitlements(tenantId: string, signal?: AbortSignal) {
  const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/entitlements", {
    params: { path: { tenantId } },
    ...(signal === undefined ? {} : { signal }),
  });
  if (data === undefined || !response.ok) throw toApiError(response, error);
  return data;
}

/** The four reads of the tab. Only the entitlements are needed to show it; the others add usage, account locks and a count. */
export function useContractLimits(tenantId: string) {
  const path = { tenantId };
  const entitlements = useQuery({
    queryKey: entitlementsKey(tenantId),
    queryFn: ({ signal }) => fetchEntitlements(tenantId, signal),
    staleTime: 30_000,
  });
  const usage = useQuery({
    queryKey: [...limitsKey(tenantId), "usage"],
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/usage", { params: { path, query: {} }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    staleTime: 30_000,
  });
  const connections = useQuery({
    queryKey: [...limitsKey(tenantId), "connections"],
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/connections", { params: { path }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    staleTime: 30_000,
  });
  const consentSources = useQuery({
    queryKey: [...limitsKey(tenantId), "consentSources"],
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/third-party-consent-sources", { params: { path }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data.length;
    },
    staleTime: 30_000,
  });
  return { entitlements, usage, connections, consentSources };
}
