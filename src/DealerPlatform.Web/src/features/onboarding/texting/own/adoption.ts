import { useQuery } from "@tanstack/react-query";
import type { components } from "../../../../api/schema";
import { readApi } from "../../../../api/client";
import { toApiError } from "../../../../api/problem";

export type AdoptionService = components["schemas"]["AdoptionService"];
export type AdoptionNumber = components["schemas"]["AdoptionNumber"];
export type AdoptionList = components["schemas"]["OpsAdoptionView"];

/**
 * The dealer's own Twilio messaging services (`listSmsAdoptionCandidates`), per brand unit. Not under the dealer's key on purpose: a
 * status change or an onboarding re-read invalidates those, and this read asks Twilio about every service and its numbers (it can take
 * a while), so it is made only when the person asks for it.
 */
export const adoptionKey = (tenantId: string, rooftopId: string | null) => ["smsAdoption", tenantId, rooftopId ?? "group"] as const;

/**
 * The adoption list, loaded only on the person's request: `load()` (one request at a time; a press while one is running joins it).
 * Never polled, never re-read on focus or reconnect, never retried by itself (a retry would ask Twilio about everything again). The
 * list can be out of date: the server decides when a service or a number is chosen.
 */
export function useAdoptionList(tenantId: string, rooftopId: string | null) {
  const query = useQuery({
    queryKey: adoptionKey(tenantId, rooftopId),
    queryFn: async ({ signal }): Promise<AdoptionList> => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/onboarding/sms/adoption", {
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
  return {
    query,
    load: () => {
      void refetch({ cancelRefetch: false });
    },
    /**
     * Loads the list again (joining a load already running) and says whether this read succeeded: `ok` with the fresh list, else the
     * error. On a failed read TanStack keeps the last list as `data`; it is not returned here, so nothing is built from an old list.
     */
    reload: async (): Promise<{ ok: true; list: AdoptionList } | { ok: false; error: unknown }> => {
      const result = await refetch({ cancelRefetch: false });
      return result.status === "success" ? { ok: true, list: result.data } : { ok: false, error: result.error };
    },
  };
}

/** Twilio's campaign status in words (`VERIFIED` is approved; the server knows `FAILED` too; anything else as Twilio says it). */
export function campaignWords(status: string | null): string {
  if (status === null) return "No campaign";
  if (status === "VERIFIED") return "Approved";
  if (status === "FAILED") return "Rejected";
  return `Not approved yet (Twilio says ${status})`;
}

/** Where one webhook points, in words: not set, a host, or a host that is DealerDynamo's own. */
export function hostWords(host: string | null, ours: boolean): string {
  if (host === null) return "not set";
  return ours ? `${host} (DealerDynamo)` : host;
}

/** One of a service's two webhook addresses: what it receives, its host and whether that host is DealerDynamo's own. */
export interface WebhookTarget {
  receives: "incoming texts" | "delivery results";
  host: string;
  ours: boolean;
}

/** The service's webhook addresses that are set, per address. */
export function webhookTargets(service: AdoptionService): WebhookTarget[] {
  const targets: WebhookTarget[] = [];
  if (service.inboundRequestHost !== null) targets.push({ receives: "incoming texts", host: service.inboundRequestHost, ours: service.inboundIsOurs });
  if (service.statusCallbackHost !== null) targets.push({ receives: "delivery results", host: service.statusCallbackHost, ours: service.statusIsOurs });
  return targets;
}

/** "incoming texts go to crm.example.com and delivery results go to status.example.com". */
export function targetWords(targets: readonly WebhookTarget[]): string {
  return targets.map((t) => `${t.receives} go to ${t.host}`).join(" and ");
}

/** What the server will refuse about a service, as far as the list shows it (it may be out of date: the server decides). */
export function serviceIssues(service: AdoptionService): string[] {
  const issues: string[] = [];
  if (service.campaignStatus !== "VERIFIED") issues.push("Its campaign is not approved, so connecting it will be refused.");
  if (service.numbers.length === 0) issues.push("It has no phone numbers, so connecting it will be refused.");
  if (service.useInboundWebhookOnNumber) issues.push("It uses each number's own webhook for incoming texts: the dealer must switch that off in Twilio first.");
  return issues;
}

/** "Unnamed service" when Twilio gives no name. */
export function serviceName(service: AdoptionService): string {
  return service.friendlyName === null || service.friendlyName.trim() === "" ? "Unnamed service" : service.friendlyName;
}
