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

/** The hosts of other systems the service's webhooks point to now (connecting replaces them): never DealerDynamo's own. */
export function foreignHosts(service: AdoptionService): string[] {
  const hosts: string[] = [];
  if (service.inboundRequestHost !== null && !service.inboundIsOurs) hosts.push(service.inboundRequestHost);
  if (service.statusCallbackHost !== null && !service.statusIsOurs) hosts.push(service.statusCallbackHost);
  return [...new Set(hosts)];
}

/** DealerDynamo's own host when the service's webhooks point there (they may be another DealerDynamo connection's). */
export function ourHost(service: AdoptionService): string | undefined {
  if (service.inboundIsOurs && service.inboundRequestHost !== null) return service.inboundRequestHost;
  if (service.statusIsOurs && service.statusCallbackHost !== null) return service.statusCallbackHost;
  return undefined;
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
