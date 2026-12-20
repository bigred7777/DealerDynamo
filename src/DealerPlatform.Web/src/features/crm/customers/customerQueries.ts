import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { readApi } from "../../../api/client";
import { readEtag } from "../../../api/etag";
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
      const { data, error, response } = await readApi.GET("/api/customers/{id}", { params: { path: { id } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return { customer: withoutSensitive(data), etag: readEtag(response) };
    },
    enabled,
  });
}

/**
 * A page of the dealership's customers (`GET /api/customers`): everyone when `text` is empty, else the server's search (an exact email,
 * an exact phone number, or the first letters of a last name or company name). The text is sent to the API only; the key holding it
 * stays in memory (`crmKeys.customers`). The previous page stays shown while the next loads.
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
    placeholderData: keepPreviousData,
  });
}

/** The If-Match value for a change to this read: its ETag, or (if a proxy dropped the header) the row version it carries, quoted. */
export function etagOf(read: CustomerRead): string {
  return read.etag ?? `"${read.customer.rowVersion}"`;
}
