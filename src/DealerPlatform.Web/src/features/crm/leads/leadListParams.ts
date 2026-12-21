import { storeDayRange } from "../crmTime";
import type { LeadStatus } from "./leadTransitions";

/** Who has the leads listed: anyone (""), me, or nobody yet (no salesperson; only for a person with `lead.assign` at the store). */
export type AssignedFilter = "" | "me" | "unassigned";

/**
 * The Leads list's filters and page (design 5.2 screen 2). They live in the page's state and in the area's memory only, never in the
 * address, storage or history state; the one exception is My day's "See all" link, whose status and "me" are read once (`presetFrom`)
 * and then taken out of the address. `from` and `to` are the store's calendar days ("yyyy-MM-dd"), "" for an open end.
 */
export interface LeadFilters {
  status: LeadStatus | "";
  assigned: AssignedFilter;
  from: string;
  to: string;
  page: number;
}

/** The list's page size (the server's default). */
export const leadPageSize = 25;

export const defaultLeadFilters: LeadFilters = { status: "", assigned: "", from: "", to: "", page: 1 };

/** The statuses, in the order the Status filter offers them. */
export const leadStatuses: readonly LeadStatus[] = ["New", "Working", "Converted", "Duplicate", "Bad", "Lost"];

/**
 * The filters an address brings (My day's "See all" link, `?status=New&assigned=me`): only a status by its exact name and
 * `assigned=me` are read, page 1 and no days; anything else is ignored. Undefined when the address brings neither. "Nobody" is never
 * taken from an address (it depends on the person's permission at the store).
 */
export function presetFrom(search: string): LeadFilters | undefined {
  const params = new URLSearchParams(search);
  const status = params.get("status");
  const known = leadStatuses.find((s) => s === status);
  const mine = params.get("assigned") === "me";
  if (known === undefined && !mine) return undefined;
  return { ...defaultLeadFilters, status: known ?? "", assigned: mine ? "me" : "" };
}

/** The filters a person may use at a store: "Nobody" only with `lead.assign` there (else Anyone). */
export function allowedFilters(filters: LeadFilters, canAssign: boolean): LeadFilters {
  return filters.assigned === "unassigned" && !canAssign ? { ...filters, assigned: "" } : filters;
}

/**
 * The filters to start from on arriving at the Leads list of `storeId` with `kept` remembered (Task 14 review I1): the same store keeps
 * its page; another store starts from page 1 with what it allows ("Nobody" falls back to Anyone without `lead.assign` there, and
 * `dropped` says so, so the page can tell the person).
 */
export function arrivalFilters(
  kept: { storeId: string | undefined; filters: LeadFilters },
  storeId: string,
  canAssign: boolean,
): { filters: LeadFilters; dropped: boolean } {
  const sameStore = kept.storeId === undefined || kept.storeId.toLowerCase() === storeId.toLowerCase();
  const filters = allowedFilters(sameStore ? kept.filters : { ...kept.filters, page: 1 }, canAssign);
  return { filters, dropped: !sameStore && filters.assigned !== kept.filters.assigned };
}

/** "order" when the first day is after the last one (both given). */
export function dayRangeProblem(from: string, to: string): "order" | undefined {
  return from !== "" && to !== "" && from > to ? "order" : undefined;
}

/** Whether any filter is set (the page aside). */
export function anyFilter(filters: LeadFilters): boolean {
  return filters.status !== "" || filters.assigned !== "" || filters.from !== "" || filters.to !== "";
}

/** Whether the list is "new and assigned to me" (My day's set, plus New leads already answered). */
export function isNewAndMine(filters: LeadFilters): boolean {
  return filters.status === "New" && filters.assigned === "me";
}

/** Whether two filter sets list the same leads (pages of one list). */
export function samePagesOf(a: LeadFilters, b: LeadFilters): boolean {
  return a.status === b.status && a.assigned === b.assigned && a.from === b.from && a.to === b.to;
}

export interface LeadListQuery {
  rooftopId: string;
  status?: LeadStatus;
  assignedTo?: "me" | "unassigned";
  receivedFrom?: string;
  receivedTo?: string;
  page: number;
  pageSize: number;
}

/**
 * The `listLeads` query for the store and filters. The days are the store's (`zone`): from the first day's midnight to the last
 * millisecond of the last day (the server's `receivedTo` includes its value; the day's end from `storeDayRange` does not).
 */
export function leadListQuery(storeId: string, filters: LeadFilters, zone: string): LeadListQuery {
  const query: LeadListQuery = { rooftopId: storeId, page: filters.page, pageSize: leadPageSize };
  if (filters.status !== "") query.status = filters.status;
  if (filters.assigned !== "") query.assignedTo = filters.assigned;
  if (filters.from !== "") query.receivedFrom = storeDayRange(filters.from, zone).from;
  if (filters.to !== "") query.receivedTo = new Date(Date.parse(storeDayRange(filters.to, zone).to) - 1).toISOString();
  return query;
}
