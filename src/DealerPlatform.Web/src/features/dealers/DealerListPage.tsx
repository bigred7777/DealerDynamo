import { useEffect, useId, useRef, type SubmitEvent } from "react";
import { Link } from "react-router";
import { ApiError, NetworkError } from "../../api/problem";
import { paths } from "../../app/paths";
import { formatDate } from "../../app/dates";
import { usePageTitle } from "../../app/usePageTitle";
import { useViewerToday } from "../../app/useViewerToday";
import {
  Banner,
  Button,
  Checkbox,
  EmptyState,
  ErrorState,
  Field,
  PageHeader,
  Pill,
  Select,
  Spinner,
  Table,
  TextInput,
  type Column,
} from "../../ui";
import shared from "../../ui/shared.module.css";
import {
  dealerPageSize,
  dealerStatuses,
  hasFilters,
  lastPageOf,
  maxSearchLength,
  showsClosed,
  type DealerListView,
  type StatusFilter,
} from "./dealerListParams";
import { accountState } from "../../app/accountState";
import { channelText, resultsAnnouncement, showingText, type ChannelSummary, type TenantSummary } from "./dealerRows";
import styles from "./DealerListPage.module.css";
import type { ViewAsClock } from "../viewas/clock";
import { ViewAsButton } from "../viewas/ViewAsButton";
import { useDealerList } from "./useDealerList";

export interface DealerListPageProps {
  /** The viewer's today, for telling a running trial from an ended one. Tests pass a fixed day; the app leaves it out. */
  today?: Date | undefined;
  /** Tests: the clock of "View as dealer admin" (a view's time left). Default the real one. */
  viewAsClock?: ViewAsClock | undefined;
}

const statusOptions: readonly StatusFilter[] = ["All", ...dealerStatuses];

function Unavailable() {
  return <span className={styles.unavailable}>Figures unavailable</span>;
}

function ChannelCell({ row, pick }: { row: TenantSummary; pick: (row: TenantSummary) => ChannelSummary | null }) {
  const value = pick(row);
  if (!row.summaryAvailable || value === null) {
    return <Unavailable />;
  }
  return (
    <span className={styles.channel}>
      <span>{channelText(value)}</span>
      {value.dealerOwned && <Pill tone="neutral">Own account</Pill>}
    </span>
  );
}

function columnsFor(today: Date, viewAsClock: ViewAsClock | undefined): Column<TenantSummary>[] {
  return [
    {
      key: "name",
      header: "Dealer",
      rowHeader: true,
      cell: (row) => <Link to={paths.dealer(row.id)}>{row.name}</Link>,
    },
    {
      key: "account",
      header: "Account",
      cell: (row) => {
        const state = accountState(row, today);
        return <Pill tone={state.tone}>{state.text}</Pill>;
      },
    },
    {
      key: "stores",
      header: "Stores",
      align: "end",
      cell: (row) => (row.summaryAvailable && row.rooftopCount !== null ? String(row.rooftopCount) : <Unavailable />),
    },
    { key: "texting", header: "Texting", cell: (row) => <ChannelCell row={row} pick={(r) => r.sms} /> },
    { key: "email", header: "Email", cell: (row) => <ChannelCell row={row} pick={(r) => r.email} /> },
    { key: "created", header: "Created", cell: (row) => formatDate(row.createdAt) },
    // "View as dealer admin" (Task 10): Trial, Active and Suspended dealers; nothing for a Closed one.
    { key: "actions", header: "Actions", cell: (row) => <ViewAsButton tenant={row} variant="link" clock={viewAsClock} /> },
  ];
}

/** The empty state's words: a search or filter that matched nothing, or no dealers to list at all. */
function emptyWords(view: DealerListView): { title: string; body: string; canClear: boolean } {
  if (hasFilters(view)) {
    return { title: "No dealers match", body: "Try a different search or status, or clear the filters.", canClear: true };
  }
  if (showsClosed(view)) {
    return { title: "No dealers yet", body: "Use New dealer to add the first one.", canClear: false };
  }
  return { title: "No open dealers", body: "Closed dealers are hidden. Turn on Show closed to see them.", canClear: false };
}

/**
 * The words for a list that could not be loaded. A refusal (403) gets the access wording. Only a failure that may pass (a 5xx, a
 * network failure, anything unexpected) offers "Try again": a 4xx answer would come back the same.
 */
function failureWords(error: unknown): { title: string; detail: string; retry: boolean; refused: boolean } {
  if (error instanceof ApiError && error.status === 403) {
    return {
      title: "You do not have access to the dealer list",
      detail: "If you think you should, ask whoever manages staff accounts.",
      retry: false,
      refused: true,
    };
  }
  const detail = error instanceof ApiError || error instanceof NetworkError ? error.message : "Something went wrong. Try again.";
  const retry = !(error instanceof ApiError && error.status < 500);
  return { title: "The dealer list could not be loaded", detail, retry, refused: false };
}

/**
 * The staff dealer list (`/dealers`): every dealer with its account status and texting and email progress, searchable, filtered
 * by status, 50 to a page. Read-only. The view lives in the address (see `useDealerList`), so a link reproduces it.
 *
 * Loading never empties the page: the first load shows the table's headers with a loading message where the rows go; a later
 * load for a change the person made keeps the previous rows and shows "Updating"; the results region is `aria-busy` meanwhile. A
 * row whose figures could not be read says so in its figure cells. A failed load shows the error, with "Try again" only for a
 * failure that may pass (5xx, network); a failed refresh keeps the rows under a warning. After a successful "Try again" focus goes
 * to the table. An ended session (401) shows the loading state while the sign-in layer takes over.
 */
export function DealerListPage({ today: fixedToday, viewAsClock }: DealerListPageProps) {
  usePageTitle("Dealers");
  // Kept current: a list left open past midnight moves to the new day (trial pills).
  const today = useViewerToday(fixedToday);
  const list = useDealerList();
  const { view, result, pastEnd } = list;
  const searchRef = useRef<HTMLInputElement>(null);
  const previousRef = useRef<HTMLButtonElement>(null);
  const nextRef = useRef<HTMLButtonElement>(null);
  /** Which paging button should take focus after a page change disables the one that was pressed. */
  const pendingFocus = useRef<"previous" | "next" | undefined>(undefined);
  /** The person pressed "Try again": when the list comes back, focus goes to it (the button they pressed is gone by then). */
  const retryFocus = useRef(false);
  const resultsRef = useRef<HTMLDivElement>(null);
  const closedReasonId = useId();

  const data = result.data;
  const signingOut = result.error instanceof ApiError && result.error.status === 401;
  // A failed refresh of a list already on screen keeps the list, with a warning; a list that never loaded shows the error.
  const hasOwnData = data !== undefined && !result.isPlaceholderData;
  const failed = result.isError && !signingOut && !hasOwnData;
  const staleAfterError = result.isError && !signingOut && hasOwnData;
  const loading = !failed && (data === undefined || pastEnd);
  // Only for a change the person made (another page, search or filter), not for a refresh in the background.
  const updating = result.isFetching && result.isPlaceholderData && !loading;
  // Not tied to fetching, so a background refresh with the same result does not announce it again.
  const settled = hasOwnData && !pastEnd;

  const total = data?.total ?? 0;
  const lastPage = lastPageOf(total);
  const atStart = view.page <= 1;
  const atEnd = view.page >= lastPage;

  useEffect(() => {
    const target = pendingFocus.current === "previous" ? previousRef.current : pendingFocus.current === "next" ? nextRef.current : null;
    // Once only: a hand-over left pending must not take focus later, on some unrelated change.
    pendingFocus.current = undefined;
    if (target !== null && !target.disabled) {
      target.focus();
    }
  }, [atStart, atEnd]);

  // After a retry the person started: once the list is back without an error, focus the table's region (focusable, named
  // "Dealers"). A retry that fails again leaves focus where it is and forgets the request.
  const recovered = hasOwnData && !result.isError && !result.isFetching;
  const retryFailed = result.isError && !result.isFetching;
  useEffect(() => {
    if (retryFailed) {
      retryFocus.current = false;
    } else if (recovered && retryFocus.current) {
      retryFocus.current = false;
      resultsRef.current?.querySelector<HTMLElement>('[role="region"]')?.focus();
    }
  }, [recovered, retryFailed]);
  const retry = () => {
    retryFocus.current = true;
    void result.refetch();
  };

  const empty = emptyWords(view);
  const staleWords = staleAfterError ? failureWords(result.error) : undefined;
  const staleTitle = staleWords?.refused === true ? staleWords.title : "The list could not be refreshed";
  // The warning is a status Banner mounted with its words, which screen readers often miss: the announcer says it too.
  const announcement = staleAfterError
    ? `${staleTitle}. The dealers below may be out of date.`
    : !settled || failed
      ? ""
      : total === 0
        ? empty.title
        : resultsAnnouncement(view.page, total);

  const onSearchSubmit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    list.applySearch();
  };

  const clearFilters = () => {
    list.clearFilters();
    searchRef.current?.focus();
  };

  const goTo = (page: number) => {
    // The pressed button turns disabled at either end, and a disabled button drops focus: hand it to the other one.
    pendingFocus.current = page >= lastPage ? "previous" : page <= 1 ? "next" : undefined;
    list.goToPage(page);
  };

  let content;
  if (failed) {
    const words = failureWords(result.error);
    content = (
      <ErrorState
        title={words.title}
        detail={words.detail}
        onRetry={words.retry ? retry : undefined}
      />
    );
  } else {
    content = (
      <Table
        caption="Dealers"
        columns={columnsFor(today, viewAsClock)}
        rows={loading ? [] : (data?.items ?? [])}
        rowKey={(row) => row.id}
        empty={
          loading ? (
            <div className={styles.loading}>
              <Spinner label="Loading dealers" showLabel />
            </div>
          ) : (
            <EmptyState
              title={empty.title}
              action={
                empty.canClear ? (
                  <Button variant="secondary" onClick={clearFilters}>
                    Clear filters
                  </Button>
                ) : undefined
              }
            >
              {empty.body}
            </EmptyState>
          )
        }
      />
    );
  }

  return (
    <>
      <PageHeader
        title="Dealers"
        actions={
          <Link to={paths.newDealer} className={styles.newDealer}>
            New dealer
          </Link>
        }
      />
      <form role="search" aria-label="Find dealers" className={styles.filters} onSubmit={onSearchSubmit}>
        <div className={styles.search}>
          <Field label="Search dealers">
            <TextInput
              ref={searchRef}
              type="search"
              value={list.searchText}
              maxLength={maxSearchLength}
              autoComplete="off"
              onChange={(event) => {
                list.setSearchText(event.target.value);
              }}
            />
          </Field>
        </div>
        <div className={styles.status}>
          <Field label="Account status">
            <Select
              value={view.status}
              onChange={(event) => {
                list.setStatus(event.target.value as StatusFilter);
              }}
            >
              {statusOptions.map((status) => (
                <option key={status} value={status}>
                  {status}
                </option>
              ))}
            </Select>
          </Field>
        </div>
        <div className={styles.closed}>
          <Checkbox
            label="Show closed"
            checked={showsClosed(view)}
            disabled={view.status === "Closed"}
            aria-describedby={view.status === "Closed" ? closedReasonId : undefined}
            onChange={(event) => {
              list.setShowClosed(event.target.checked);
            }}
          />
          {view.status === "Closed" && (
            <p id={closedReasonId} className={styles.closedReason}>
              Always on when the status is Closed.
            </p>
          )}
        </div>
      </form>

      <div className={styles.results}>
        {staleWords !== undefined && (
          <Banner tone="warn" title={staleTitle} action={staleWords.retry ? { label: "Try again", onClick: retry } : undefined}>
            {staleWords.detail} The dealers below may be out of date.
          </Banner>
        )}
        <div className={styles.resultsBar}>
          <p className={styles.summary}>
            {!failed && !loading && data !== undefined && data.total > 0 ? showingText(data.skip / dealerPageSize + 1, data.total) : null}
          </p>
          <span role="status" className={styles.updating}>
            {updating ? "Updating" : null}
          </span>
        </div>
        <div ref={resultsRef} className={styles.resultsBody} aria-busy={loading || updating}>
          {content}
          {!failed && !loading && total > 0 && (
            <nav aria-label="Dealer list pages" className={styles.pager}>
              <Button
                ref={previousRef}
                variant="secondary"
                disabled={atStart}
                onClick={() => {
                  goTo(view.page - 1);
                }}
              >
                Previous
              </Button>
              <Button
                ref={nextRef}
                variant="secondary"
                disabled={atEnd}
                onClick={() => {
                  goTo(view.page + 1);
                }}
              >
                Next
              </Button>
            </nav>
          )}
        </div>
      </div>
      <div data-testid="dealer-results-announcer" aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
        {announcement}
      </div>
    </>
  );
}
