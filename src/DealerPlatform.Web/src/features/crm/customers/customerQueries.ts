import { useQuery } from "@tanstack/react-query";
import { readApi } from "../../../api/client";
import { ifMatchFromRowVersion, readEtag } from "../../../api/etag";
import { toApiError } from "../../../api/problem";
import { crmKeys } from "../crmKeys";
import type { Customer360 } from "../crmTypes";

/** The Customers list's page size (the server's default). */
export const customerPageSize = 25;

/**
 * A customer as these screens keep it: the server's customer page WITHOUT the last four of the SSN and the sensitive record's version.
 * The server sends both to everyone with `customer.read` (Task 1); no CRM screen may show, log, keep or send them back (design 10, item
 * 4), so they are taken out right where the answer is read, before anything else (the query cache included) sees it. This is the one
 * module that names them.
 */
export type CustomerRecord = Omit<Customer360, "ssnLast4" | "sensitiveRowVersion">;

/** The customer page's answer as kept: the customer, and the ETag of that read (If-Match for a profile change). */
export interface CustomerRead {
  customer: CustomerRecord;
  etag: string | undefined;
}

/** The answer without the two sensitive members. Their values are dropped here and never copied anywhere. */
export function withoutSensitive(answer: Customer360): CustomerRecord {
  // eslint-disable-next-line @typescript-eslint/no-unused-vars
  const { ssnLast4, sensitiveRowVersion, ...customer } = answer;
  return customer;
}

/** One customer (`GET /api/customers/{id}`), with its ETag. A 404 is an `ApiError` the page turns into the area's not-found page. */
export function useCustomer(id: string, enabled = true) {
  return useQuery({
    queryKey: crmKeys.customer(id),
    queryFn: async ({ signal }): Promise<CustomerRead> => {
      // Never stored by the browser: the answer carries data no CRM screen keeps (the server also says no-store).
      const { data, error, response } = await readApi.GET("/api/customers/{id}", { params: { path: { id } }, signal, cache: "no-store" });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return { customer: withoutSensitive(data), etag: readEtag(response) };
    },
    enabled,
  });
}

/**
 * A page of the dealership's customers (`GET /api/customers`): everyone when `text` is empty, else the server's search (an exact email,
 * an exact phone number, or the first letters of a last name or company name). The text is sent to the API only; the key holding it
 * stays in memory (`crmKeys.customers`). The previous page stays shown while the next page of the same search loads.
 */
export function useCustomerSearch(text: string, page: number) {
  return useQuery({
    queryKey: crmKeys.customers(text, page),
    queryFn: async ({ signal }) => {
      const query = text === "" ? { page, pageSize: customerPageSize } : { q: text, page, pageSize: customerPageSize };
      const { data, error, response } = await readApi.GET("/api/customers", { params: { query }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    // The previous rows stay only while another page of the SAME search loads: a new search shows no old rows and announces no old count.
    placeholderData: (previous, previousQuery) => (previousQuery?.queryKey[2] === text ? previous : undefined),
  });
}

/** How many customers a search inside a dialog shows (the first page of the server's order). */
export const customerPickSize = 10;

/**
 * The customers a search inside a dialog finds (Task 15's `CustomerSearchField`): the server's own search, first page only, read only
 * once the person has searched (`text` not empty). The key holds the text in memory only, under every customer list (so a write that
 * changes a list row reads it again).
 */
export function useCustomerPick(text: string) {
  return useQuery({
    queryKey: [...crmKeys.customerLists(), "pick", text] as const,
    enabled: text !== "",
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/api/customers", { params: { query: { q: text, page: 1, pageSize: customerPickSize } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
  });
}

/**
 * The If-Match value for a change to this read: always the row version the answer's body carries (the same value as its ETag header,
 * but immune to a proxy that drops or weakens the header).
 */
export function etagOf(read: CustomerRead): string {
  return ifMatchFromRowVersion(read.customer.rowVersion)["If-Match"];
}
