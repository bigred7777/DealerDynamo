import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useCallback, useEffect, useMemo, useState } from "react";
import { NavigationType, useLocation, useNavigate, useNavigationType } from "react-router";
import { readApi } from "../../api/client";
import { toApiError } from "../../api/problem";
import {
  dealerListSearch,
  defaultDealerListView,
  lastPageOf,
  normaliseSearch,
  parseDealerListParams,
  searchDebounceMs,
  tenantListQuery,
  type DealerListView,
  type StatusFilter,
  type TenantListQuery,
} from "./dealerListParams";

/** The dealer list's query keys: every list request is under `["tenants", "list"]`, keyed on its exact parameters. */
export const tenantListKey = (query: TenantListQuery) => ["tenants", "list", query] as const;

/**
 * The dealer list's state and data. The view (search, status, "Show closed", page) lives in the address's query string, so a link
 * reproduces it. Typing changes `searchText` at once and the address after `searchDebounceMs` of quiet, as a history replace; a
 * filter or page change is a new history entry. A search or filter change goes back to page 1.
 *
 * The list is fetched with TanStack Query keyed on the request's parameters. While another page or filter loads, the previous
 * result stays (`isPlaceholderData`), so the table does not empty and jump. A page past the end (for example after results shrank)
 * is replaced in the address with the last page that exists; until that page arrives `pastEnd` is true and the page shows the
 * loading state. Back or Forward drops a search still waiting to be applied.
 */
export function useDealerList() {
  const location = useLocation();
  const navigate = useNavigate();
  const navigationType = useNavigationType();
  const view = useMemo(() => parseDealerListParams(new URLSearchParams(location.search)), [location.search]);

  // What is in the search box. Whenever the address moves to another entry (Back, Forward, a link, Clear filters) and the box says
  // something else, the box takes the address's search, so a search still waiting is dropped rather than applied to the entry
  // landed on. Our own debounced replace matches the box, so it is left alone (a trailing space being typed is kept); Back and
  // Forward (a POP) always reset it.
  const [searchText, setSearchText] = useState(view.q);
  const [followed, setFollowed] = useState({ q: view.q, key: location.key });
  if (followed.q !== view.q || followed.key !== location.key) {
    setFollowed({ q: view.q, key: location.key });
    const popped = followed.key !== location.key && navigationType === NavigationType.Pop;
    if (popped || normaliseSearch(searchText) !== view.q) {
      setSearchText(view.q);
    }
  }

  const go = useCallback(
    (next: DealerListView, replace: boolean) => {
      void navigate({ pathname: location.pathname, search: dealerListSearch(next) }, { replace });
    },
    [navigate, location.pathname],
  );

  /** The view with the typed search applied (a pending debounce is folded into the next change rather than lost). */
  const typed = useMemo(() => ({ ...view, q: normaliseSearch(searchText) }), [view, searchText]);

  // Apply the typed search after a pause, as a replace, back on page 1.
  useEffect(() => {
    if (typed.q === view.q) return;
    const timer = setTimeout(() => {
      go({ ...typed, page: 1 }, true);
    }, searchDebounceMs);
    return () => {
      clearTimeout(timer);
    };
  }, [typed, view.q, go]);

  const query = tenantListQuery(view);
  const result = useQuery({
    queryKey: tenantListKey(query),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/ops/tenants", { params: { query }, signal });
      if (data === undefined || !response.ok) {
        throw toApiError(response, error);
      }
      // Which rows these are, so the summary describes the rows on screen even while they stand in for the next page.
      return { ...data, skip: query.skip };
    },
    placeholderData: keepPreviousData,
    // Returning to the tab within this time does not ask again; a change of search, filter or page always does.
    staleTime: 30_000,
  });

  // Past the last page (for example after results shrank): the address is replaced with the last page that exists (page 1, and
  // so no `page`, when nothing matches), so Back does not return to the empty page. Any empty answer for a page above 1 counts
  // as past the end until the corrected page arrives, also while it stands in as the placeholder, so the page shows its loading
  // state rather than an empty state or impossible figures. Only the view's own answer rewrites the address.
  const data = result.data;
  const pastEnd = data !== undefined && data.items.length === 0 && view.page > 1;
  const correct = pastEnd && !result.isPlaceholderData;
  useEffect(() => {
    if (correct) {
      go({ ...view, page: lastPageOf(data.total) }, true);
    }
  }, [correct, data, view, go]);

  return {
    view,
    searchText,
    setSearchText,
    /** Applies the typed search now (Enter), as a replace. */
    applySearch: () => {
      if (typed.q !== view.q) go({ ...typed, page: 1 }, true);
    },
    setStatus: (status: StatusFilter) => {
      go({ ...typed, status, page: 1 }, false);
    },
    setShowClosed: (closed: boolean) => {
      go({ ...typed, closed, page: 1 }, false);
    },
    goToPage: (page: number) => {
      // A search typed but not yet applied changes the results, so it starts again from page 1.
      go({ ...typed, page: typed.q === view.q ? page : 1 }, false);
    },
    clearFilters: () => {
      setSearchText("");
      go(defaultDealerListView, false);
    },
    result,
    pastEnd,
  };
}
