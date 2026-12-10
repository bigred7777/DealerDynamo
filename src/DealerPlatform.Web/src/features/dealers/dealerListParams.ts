/**
 * The dealer list's view (search, status filter, "Show closed" and page) as it lives in the address's query string, and the
 * `GET /ops/tenants` parameters it asks for. Pure functions, so the rules are tested on their own.
 *
 * Query string: `?q=` the search, `?status=` the status filter (left out for All), `?closed=1` for "Show closed", `?page=` the page,
 * 1-based (left out for page 1). Anything unknown or malformed reads as the default, without an error.
 */

/** Rows per page. The API's own default is the same, and it caps `take` at 100. */
export const dealerPageSize = 50;

/** How long typing must pause before the search is applied. */
export const searchDebounceMs = 300;

/** The longest search the API accepts (after trimming); longer is cut, not sent. */
export const maxSearchLength = 100;

/** The highest page read from the address; anything larger reads as this (the API's `skip` is a 32-bit number). */
const maxPage = 1_000_000;

export const dealerStatuses = ["Trial", "Active", "Suspended", "Closed"] as const;
export type DealerStatus = (typeof dealerStatuses)[number];
export type StatusFilter = "All" | DealerStatus;

export interface DealerListView {
  /** Trimmed, at most `maxSearchLength` characters; "" for none. */
  q: string;
  status: StatusFilter;
  /** The person's "Show closed" choice. Status Closed shows closed dealers whatever this is. */
  closed: boolean;
  /** 1-based. */
  page: number;
}

export const defaultDealerListView: DealerListView = { q: "", status: "All", closed: false, page: 1 };

/** The search as it is applied: trimmed and cut to `maxSearchLength`. */
export function normaliseSearch(text: string): string {
  return text.trim().slice(0, maxSearchLength).trim();
}

function parseStatus(value: string | null): StatusFilter {
  if (value === null) return "All";
  return dealerStatuses.find((status) => status.toLowerCase() === value.toLowerCase()) ?? "All";
}

function parsePage(value: string | null): number {
  if (value === null || !/^[1-9][0-9]*$/.test(value)) return 1;
  return Math.min(Number(value), maxPage);
}

/** The view a query string describes. */
export function parseDealerListParams(params: URLSearchParams): DealerListView {
  return {
    q: normaliseSearch(params.get("q") ?? ""),
    status: parseStatus(params.get("status")),
    closed: params.get("closed") === "1",
    page: parsePage(params.get("page")),
  };
}

/** The query string for a view, "?…" or "" when every value is the default. Values in a fixed order, defaults left out. */
export function dealerListSearch(view: DealerListView): string {
  const params = new URLSearchParams();
  const q = normaliseSearch(view.q);
  if (q !== "") params.set("q", q);
  if (view.status !== "All") params.set("status", view.status);
  if (view.closed) params.set("closed", "1");
  if (view.page > 1) params.set("page", String(view.page));
  const text = params.toString();
  return text === "" ? "" : `?${text}`;
}

export interface TenantListQuery {
  search?: string;
  status?: DealerStatus;
  includeClosed?: boolean;
  skip: number;
  take: number;
}

/** Whether closed dealers are listed: the person's choice, or always with status Closed. */
export function showsClosed(view: DealerListView): boolean {
  return view.closed || view.status === "Closed";
}

/** The `GET /ops/tenants` query for a view. Defaults are left out, so the request (and the cache key) stays small. */
export function tenantListQuery(view: DealerListView): TenantListQuery {
  return {
    ...(view.q === "" ? {} : { search: view.q }),
    ...(view.status === "All" ? {} : { status: view.status }),
    ...(showsClosed(view) ? { includeClosed: true } : {}),
    skip: (view.page - 1) * dealerPageSize,
    take: dealerPageSize,
  };
}

/** Whether a search or a status filter narrows the list ("Show closed" only widens it, so it is not counted). */
export function hasFilters(view: DealerListView): boolean {
  return view.q !== "" || view.status !== "All";
}

/** The last page that exists for `total` dealers; 1 when there are none. */
export function lastPageOf(total: number): number {
  return Math.max(1, Math.ceil(total / dealerPageSize));
}
