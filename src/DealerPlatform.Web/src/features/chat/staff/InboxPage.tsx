import { Link } from "react-router";
import { ApiError, NetworkError } from "../../../api/problem";
import { accountState } from "../../../app/accountState";
import { formatInstant } from "../../../app/dates";
import { paths } from "../../../app/paths";
import { usePageTitle } from "../../../app/usePageTitle";
import { Banner, EmptyState, ErrorState, PageHeader, Pill, Spinner, Table, type Column } from "../../../ui";
import { useStaffChatNow } from "./staffClock";
import styles from "./StaffChatPages.module.css";
import { staffWords } from "./staffWords";
import { useStaffInbox, type StaffInboxRow } from "./useStaffInbox";

function columnsFor(now: () => Date): Column<StaffInboxRow>[] {
  return [
    {
      key: "dealer",
      header: staffWords.columns.dealer,
      rowHeader: true,
      cell: (row) => <Link to={paths.staffChat.dealer(row.tenantId)}>{row.name}</Link>,
    },
    {
      key: "account",
      header: staffWords.columns.account,
      cell: (row) => {
        // The inbox carries no trial end: a trial reads "Trial" here (the dealer's own page has the date).
        const state = accountState({ status: row.status, trialEndsAt: null }, now());
        return <Pill tone={state.tone}>{state.text}</Pill>;
      },
    },
    {
      key: "conversation",
      header: staffWords.columns.conversation,
      cell: (row) =>
        row.status === "Closed" ? (
          <span className={styles.muted}>{staffWords.closedRow}</span>
        ) : row.waitingSince !== null ? (
          <span className={styles.waiting}>{staffWords.waitingSince(formatInstant(row.waitingSince))}</span>
        ) : (
          <span className={styles.muted}>{staffWords.answered}</span>
        ),
    },
    { key: "last", header: staffWords.columns.lastMessage, cell: (row) => formatInstant(row.lastMessageAt) },
  ];
}

function failureWords(error: unknown): { title: string; detail: string; retry: boolean } {
  if (error instanceof ApiError && error.status === 403) {
    return { title: staffWords.refused, detail: staffWords.refusedDetail, retry: false };
  }
  const detail = error instanceof ApiError || error instanceof NetworkError ? error.message : staffWords.somethingWrong;
  return { title: staffWords.loadFailed, detail, retry: !(error instanceof ApiError && error.status < 500) };
}

/**
 * The staff inbox (`/chats`, chat plan Task 9; design 5.2): every dealership with a support conversation, in the server's order (waiting
 * first, longest wait first, then the rest newest first), never re-sorted here. Each row: the dealer (a link to its conversation), its
 * account pill, "Waiting since {time}" or "Answered" ("Closed. No reply possible." for a Closed dealer, which is never waiting), and the
 * time of the last message. Above the table, how many are waiting, in a polite region (heard when it changes). Dealerships that never
 * wrote are not listed: the empty state says where to start a conversation.
 *
 * Kept current without any action: a `support` nudge of any dealership (the menu's `useChatCountsLive`, same query), a reconnect, focus.
 * A first load that fails shows the error ("Try again" only for a failure that may pass); a failed refresh keeps the rows under a warning.
 */
export function InboxPage() {
  usePageTitle(staffWords.title);
  const now = useStaffChatNow();
  const inbox = useStaffInbox();
  const data = inbox.data;
  const signingOut = inbox.error instanceof ApiError && inbox.error.status === 401;
  const failed = inbox.isError && data === undefined && !signingOut;
  const stale = inbox.isError && data !== undefined && !signingOut;
  const retry = () => {
    void inbox.refetch();
  };

  let content;
  if (failed) {
    const words = failureWords(inbox.error);
    content = <ErrorState title={words.title} detail={words.detail} onRetry={words.retry ? retry : undefined} />;
  } else {
    content = (
      <Table
        caption={staffWords.caption}
        columns={columnsFor(now)}
        rows={data?.items ?? []}
        rowKey={(row) => row.tenantId}
        empty={
          data === undefined ? (
            <div className={styles.loading}>
              <Spinner label={staffWords.loading} showLabel />
            </div>
          ) : (
            <EmptyState title={staffWords.emptyTitle} action={<Link to={paths.dealers}>{staffWords.goToDealers}</Link>}>
              {staffWords.emptyBody}
            </EmptyState>
          )
        }
      />
    );
  }

  const staleWords = stale ? failureWords(inbox.error) : undefined;
  return (
    <div className={styles.page}>
      <PageHeader title={staffWords.title} />
      <p className={styles.intro}>{staffWords.intro}</p>
      <p className={styles.summary} aria-live="polite" aria-atomic="true">
        {data === undefined ? "" : staffWords.summary(data.waiting)}
      </p>
      <div className={styles.results} aria-busy={data === undefined && !failed}>
        {staleWords !== undefined && (
          <Banner
            tone="warn"
            title={staffWords.refreshFailed}
            action={staleWords.retry ? { label: staffWords.tryAgain, onClick: retry } : undefined}
          >
            {staffWords.refreshFailedDetail}
          </Banner>
        )}
        {content}
      </div>
    </div>
  );
}
