import { useQuery } from "@tanstack/react-query";
import { readApi } from "../../api/client";
import { toApiError } from "../../api/problem";
import { dealerKey } from "../dealers/useDealer";
import { entitlementsKey, fetchEntitlements } from "../limits/useContractLimits";

/**
 * The query keys of the settings tab, under the dealer's key (`["tenants", "detail", id, "settings", ...]`), so a status change
 * (which invalidates `["tenants"]`) refreshes them too. After a settings write, invalidate `settingsKey(id)`; after an approved lead
 * source write, also the contract limits tab's count (`consentCountKey`).
 */
export const settingsKey = (tenantId: string) => [...dealerKey(tenantId), "settings"] as const;
export const settingsListKey = (tenantId: string, rooftopId: string | null) => [...settingsKey(tenantId), "list", rooftopId ?? "group"] as const;
export const consentSourcesKey = (tenantId: string) => [...settingsKey(tenantId), "consentSources"] as const;
export const leadSourcesKey = (tenantId: string) => [...settingsKey(tenantId), "leadSources"] as const;
/** The contract limits tab's count of approved lead sources (see `useContractLimits`). */
export const consentCountKey = (tenantId: string) => [...dealerKey(tenantId), "limits", "consentSources"] as const;

/** `GET /ops/tenants/{tenantId}/settings` at a level: every setting's value there, where it comes from, and the row version there. */
export async function fetchSettingsList(tenantId: string, rooftopId: string | null, signal?: AbortSignal) {
  const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/settings", {
    params: { path: { tenantId }, query: rooftopId === null ? {} : { rooftopId } },
    ...(signal === undefined ? {} : { signal }),
  });
  if (data === undefined || !response.ok) throw toApiError(response, error);
  return data;
}

/** The settings list at a level, through the shared query (see `fetchSettingsList`). */
export function useSettingsList(tenantId: string, rooftopId: string | null) {
  return useQuery({
    queryKey: settingsListKey(tenantId, rooftopId),
    queryFn: ({ signal }) => fetchSettingsList(tenantId, rooftopId, signal),
    staleTime: 30_000,
  });
}

/** The approved lead sources, the dealer's lead sources to pick from, and the contract limits (whether the override is allowed). */
export function useLeadSources(tenantId: string) {
  const path = { tenantId };
  const approved = useQuery({
    queryKey: consentSourcesKey(tenantId),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/third-party-consent-sources", { params: { path }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    staleTime: 30_000,
  });
  const available = useQuery({
    queryKey: leadSourcesKey(tenantId),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/lead-sources", { params: { path }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    staleTime: 30_000,
  });
  const entitlements = useQuery({
    queryKey: entitlementsKey(tenantId),
    queryFn: ({ signal }) => fetchEntitlements(tenantId, signal),
    staleTime: 30_000,
  });
  return { approved, available, entitlements };
}
