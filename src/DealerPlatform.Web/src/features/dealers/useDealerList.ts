import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useCallback, useEffect, useMemo, useState } from "react";
import { useLocation, useNavigate } from "react-router";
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
 * is replaced in the address with the last page that exists; until then `pastEnd` is true and the page shows the loading state.
 */
export function useDealerList() {
  const location = useLocation();
  const navigate = useNavigate();
  const view = useMemo(() => parseDealerListParams(new URLSearchParams(location.search)), [location.search]);

  // What is in the search box. It follows the address when the address changes some other way (Back, Forward, Clear filters),
  // unless the box already says the same thing (so a trailing space being typed is not taken away).
  const [searchText, setSearchText] = useState(view.q);
  const [followedQ, setFollowedQ] = useState(view.q);
  if (followedQ !== view.q) {
    setFollowedQ(view.q);
    if (normaliseSearch(searchText) !== view.q) {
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
  });

  // Past the last page: show the last page that exists instead (a replace, so Back does not return to the empty page).
  const data = result.data;
  const pastEnd = data !== undefined && !result.isPlaceholderData && data.items.length === 0 && data.total > 0 && view.page > 1;
  useEffect(() => {
    if (pastEnd) {
      go({ ...view, page: lastPageOf(data.total) }, true);
    }
  }, [pastEnd, data, view, go]);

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
