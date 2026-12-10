import { useQuery } from "@tanstack/react-query";
import { useCallback } from "react";
import { readApi } from "../../../api/client";
import { toApiError } from "../../../api/problem";
import type { components } from "../../../api/schema";

export type OwnDomainRecords = components["schemas"]["OwnDomainRecords"];
export type DnsRecord = components["schemas"]["DnsRecordView"];

/** The DMARC record the dealer must publish: the minimum DealerDynamo accepts (`DmarcRecord.IsValid`: `v=DMARC1` and a `p=` policy). */
export const dmarcValue = "v=DMARC1; p=none";
export const dmarcHost = (domain: string) => `_dmarc.${domain}`;

/**
 * A unit's own domain and its DNS records as SendGrid has them (`getEmailOwnDomain`). Not under the dealer's key on purpose: a status
 * change or an onboarding re-read invalidates those, and this read asks SendGrid. Loaded only when the person asks, or once when the step
 * is opened: never polled, never re-read on focus or reconnect, never retried by itself. The records are not secrets but are not logged.
 */
export const ownDomainKey = (tenantId: string, rooftopId: string | null) => ["emailOwnDomain", tenantId, rooftopId ?? "group"] as const;

export function useOwnDomainRecords(tenantId: string, rooftopId: string | null) {
  const query = useQuery({
    queryKey: ownDomainKey(tenantId, rooftopId),
    queryFn: async ({ signal }): Promise<OwnDomainRecords> => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/onboarding/email/own-domain", {
        params: { path: { tenantId }, query: rooftopId === null ? {} : { rooftopId } },
        signal,
      });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    enabled: false,
    staleTime: Number.POSITIVE_INFINITY,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    retry: false,
  });
  const { refetch } = query;
  // Stable across renders: effects and handlers may depend on them without running again on every render.
  const load = useCallback(() => {
    void refetch({ cancelRefetch: false });
  }, [refetch]);
  const reload = useCallback(async () => {
    await refetch({ cancelRefetch: false });
  }, [refetch]);
  return {
    query,
    /** Loads the records (a press while a load runs joins it). */
    load,
    /** The same, awaited: for a check that reads the records once more inside its own busy state. */
    reload,
  };
}

export type OwnDomainRecordsQuery = ReturnType<typeof useOwnDomainRecords>;
