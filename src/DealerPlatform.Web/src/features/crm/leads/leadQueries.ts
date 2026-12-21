import { queryOptions, useQuery } from "@tanstack/react-query";
import { readApi } from "../../../api/client";
import { toApiError } from "../../../api/problem";
import { crmKeys } from "../crmKeys";
import type { CustomerOpportunityView, LeadDetail, LeadSourceOption, OpportunityDetail } from "../crmTypes";
import type { CustomerRecord } from "../customers/customerQueries";
import { leadListQuery, samePagesOf, type LeadFilters } from "./leadListParams";
import { isOpenStage } from "./leadTransitions";

/**
 * One lead (`getLead`, `lead.read` at the lead's own store; 404 elsewhere, which the page turns into the area's not-found page). Kept
 * under `crmKeys.lead`, so the live updates (Task 9), a logged call and a sent message read it again. Its body carries the row version
 * every change sends back as If-Match.
 */
export function useLead(id: string) {
  return useQuery(leadQueryOptions(id));
}

/** The lead read as the lead page reads it (same key, same answer), for other pages that need a lead's store (Task 15's Tasks page). */
export function leadQueryOptions(id: string) {
  return queryOptions({
    queryKey: crmKeys.lead(id),
    queryFn: async ({ signal }): Promise<LeadDetail> => {
      const { data, error, response } = await readApi.GET("/api/leads/{id}", { params: { path: { id } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
  });
}

/** The opportunity read as the lead page reads it (same key, same answer). */
export function opportunityQueryOptions(id: string) {
  return queryOptions({
    queryKey: crmKeys.opportunity(id),
    queryFn: async ({ signal }): Promise<OpportunityDetail> => {
      const { data, error, response } = await readApi.GET("/api/opportunities/{id}", { params: { path: { id } }, signal });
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
  return useQuery({ ...opportunityQueryOptions(id ?? ""), enabled: id !== undefined });
}

/**
 * The lead's opportunity as the customer page lists it (by `leadId`; only Sales leads that are not duplicates have one): the open one
 * if there is one, else the newest. Undefined when the lead has none.
 */
export function leadOpportunity(customer: Pick<CustomerRecord, "opportunities">, leadId: string): CustomerOpportunityView | undefined {
  const mine = customer.opportunities.filter((o) => o.leadId !== null && o.leadId.toLowerCase() === leadId.toLowerCase());
  return mine.find((o) => isOpenStage(o.stage)) ?? mine[0];
}

/**
 * A page of a store's leads (`listLeads`, `lead.read` at the store), newest first, with the filters (`leadListQuery`, the store's days in
 * `zone`). Kept under `crmKeys.leads(store, filters)`: the key holds the store, the filter values and the page, never a customer's data.
 * The page being left stays shown only while another page of the SAME store and filters loads; a new filter or store shows no old rows.
 */
export function useLeadList(storeId: string, filters: LeadFilters, zone: string) {
  return useQuery({
    queryKey: crmKeys.leads(storeId, filters),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/api/leads", { params: { query: leadListQuery(storeId, filters, zone) }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    placeholderData: (previous, previousQuery) => {
      const key = previousQuery?.queryKey;
      if (key === undefined || key[2] !== storeId.toLowerCase()) return undefined;
      return samePagesOf(key[3] as LeadFilters, filters) ? previous : undefined;
    },
  });
}

/** How many of the store's newest leads the check after an unclear New lead save shows. */
export const newestLeadsShown = 5;

/**
 * A store's newest leads (first page, `newestLeadsShown` rows, newest first): the check after a New lead save whose outcome is unclear
 * (did the first save make it?). No start time is sent, so this browser's clock decides nothing (Task 14 review m2); `attempt` makes
 * each unclear outcome read them afresh. Under the store's lead lists, so a push or a later write reads it again.
 */
export function useNewestLeads(storeId: string, attempt: number) {
  return useQuery({
    queryKey: crmKeys.leads(storeId, { newest: attempt }),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/api/leads", {
        params: { query: { rooftopId: storeId, page: 1, pageSize: newestLeadsShown } },
        signal,
      });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
  });
}

/**
 * The dealership's lead sources (`listLeadSources`: by name, at most 500, no word when there are more), for New lead's suggestions.
 * Read only for a person with `lead.read` somewhere (the server refuses anyone else). A source past the 500th is not suggested, but
 * typing its exact name still reuses it: the server finds sources by name.
 */
export function useLeadSources(enabled: boolean) {
  return useQuery({
    queryKey: crmKeys.sources(),
    enabled,
    queryFn: async ({ signal }): Promise<LeadSourceOption[]> => {
      const { data, error, response } = await readApi.GET("/api/crm/lead-sources", { signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
  });
}
