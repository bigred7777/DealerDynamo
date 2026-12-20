import { useQuery } from "@tanstack/react-query";
import { readApi } from "../../../api/client";
import { toApiError } from "../../../api/problem";
import { crmKeys } from "../crmKeys";
import type { CustomerOpportunityView, LeadDetail, OpportunityDetail } from "../crmTypes";
import type { CustomerRecord } from "../customers/customerQueries";
import { isOpenStage } from "./leadTransitions";

/**
 * One lead (`getLead`, `lead.read` at the lead's own store; 404 elsewhere, which the page turns into the area's not-found page). Kept
 * under `crmKeys.lead`, so the live updates (Task 9), a logged call and a sent message read it again. Its body carries the row version
 * every change sends back as If-Match.
 */
export function useLead(id: string) {
  return useQuery({
    queryKey: crmKeys.lead(id),
    queryFn: async ({ signal }): Promise<LeadDetail> => {
      const { data, error, response } = await readApi.GET("/api/leads/{id}", { params: { path: { id } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
  });
}

/** The lead read now, for a Reload: the fresh row, or the refusal. */
export async function readLead(id: string): Promise<LeadDetail> {
  const { data, error, response } = await readApi.GET("/api/leads/{id}", { params: { path: { id } } });
  if (data === undefined || !response.ok) throw toApiError(response, error);
  return data;
}

/** One opportunity (`getOpportunity`), for its stage, lost reason and the version a stage move sends. */
export function useOpportunity(id: string | undefined) {
  return useQuery({
    queryKey: crmKeys.opportunity(id ?? ""),
    enabled: id !== undefined,
    queryFn: async ({ signal }): Promise<OpportunityDetail> => {
      const { data, error, response } = await readApi.GET("/api/opportunities/{id}", { params: { path: { id: id ?? "" } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
  });
}

/**
 * The lead's opportunity as the customer page lists it (by `leadId`; only Sales leads that are not duplicates have one): the open one
 * if there is one, else the newest. Undefined when the lead has none.
 */
export function leadOpportunity(customer: Pick<CustomerRecord, "opportunities">, leadId: string): CustomerOpportunityView | undefined {
  const mine = customer.opportunities.filter((o) => o.leadId !== null && o.leadId.toLowerCase() === leadId.toLowerCase());
  return mine.find((o) => isOpenStage(o.stage)) ?? mine[0];
}
