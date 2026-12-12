import { useQueryClient, type QueryKey } from "@tanstack/react-query";
import { useCallback, useEffect, useMemo, useRef, useSyncExternalStore } from "react";
import { Link, useParams } from "react-router";
import { ApiError, NetworkError } from "../../../api/problem";
import { accountState } from "../../../app/accountState";
import { formatInstant } from "../../../app/dates";
import { NotFoundPage } from "../../../app/NotFoundPage";
import { isTenantId, paths } from "../../../app/paths";
import { usePageTitle } from "../../../app/usePageTitle";
import { Banner, ErrorState, PageHeader, Pill, Spinner } from "../../../ui";
import { dealerKey, useDealer, type TenantDetail } from "../../dealers/useDealer";
import type { ConversationPage } from "../chatModel";
import { chatKeys, staffSupportSource } from "../chatQueries";
import { ConversationView } from "../parts/ConversationView";
import { useStaffChatNow } from "./staffClock";
import styles from "./StaffChatPages.module.css";
import { staffWords } from "./staffWords";
import { useStaffInbox } from "./useStaffInbox";

const inboxCrumb = { label: staffWords.title, to: paths.staffChat.inbox };

/**
 * Whether the conversation held under `key` says the dealer is Closed, read from the cache without observing the query (an observer
 * here would bring its own options to the conversation's query): `ConversationView` owns that query.
 */
function useCachedClosed(key: QueryKey): boolean {
  const queryClient = useQueryClient();
  const subscribe = useCallback((listener: () => void) => queryClient.getQueryCache().subscribe(listener), [queryClient]);
  return useSyncExternalStore(subscribe, () => queryClient.getQueryData<ConversationPage>(key)?.closed === true);
}

function DealerLoading() {
  usePageTitle(staffWords.dealer);
  return (
    <div className={styles.loading}>
      <Spinner label={staffWords.loadingDealer} showLabel />
    </div>
  );
}

function DealerFailed({ error, onRetry }: { error: unknown; onRetry: () => void }) {
  usePageTitle(staffWords.dealerNotLoaded);
  const refused = error instanceof ApiError && error.status === 403;
  const retry = !(error instanceof ApiError && error.status < 500);
  const detail = refused
    ? staffWords.refusedDetail
    : error instanceof ApiError || error instanceof NetworkError
      ? error.message
      : staffWords.somethingWrong;
  return (
    <div className={styles.page}>
      <PageHeader title={staffWords.dealerNotLoaded} breadcrumb={[inboxCrumb, { label: staffWords.dealer }]} />
      <ErrorState title={refused ? staffWords.dealerRefused : staffWords.dealerFailed} detail={detail} onRetry={retry ? onRetry : undefined} />
    </div>
  );
}

/** The conversation page once the dealer has loaded. */
function DealerChat({ tenant }: { tenant: TenantDetail }) {
  const queryClient = useQueryClient();
  const now = useStaffChatNow();
  usePageTitle(staffWords.dealerTitle(tenant.name));
  const id = tenant.id.toLowerCase();
  const source = useMemo(() => staffSupportSource(id), [id]);
  const inbox = useStaffInbox();
  const waitingSince = inbox.data?.items.find((row) => row.tenantId.toLowerCase() === id)?.waitingSince ?? null;
  const account = accountState(tenant, now());

  // The conversation found the dealer Closed (a reply refused, or a read) while this page still shows it open: the dealer and the
  // inbox are read again, once, so the header and the menu count agree with the conversation.
  const conversationClosed = useCachedClosed(source.key);
  const dealerClosed = tenant.status === "Closed";
  const followedUp = useRef(false);
  useEffect(() => {
    if (!conversationClosed || dealerClosed || followedUp.current) return;
    followedUp.current = true;
    void queryClient.invalidateQueries({ queryKey: dealerKey(id), exact: true });
    void queryClient.invalidateQueries({ queryKey: chatKeys.staffInbox, exact: true });
  }, [conversationClosed, dealerClosed, id, queryClient]);

  return (
    <div className={styles.page}>
      <PageHeader
        title={tenant.name}
        breadcrumb={[inboxCrumb, { label: tenant.name }]}
        actions={<Link to={paths.dealer(tenant.id)}>{staffWords.openDealerPage}</Link>}
      />
      <div className={styles.status}>
        <Pill tone={account.tone}>{account.text}</Pill>
        {waitingSince !== null && !dealerClosed && <span>{staffWords.waitingSince(formatInstant(waitingSince))}</span>}
      </div>
      {tenant.status === "Suspended" && (
        <Banner tone="info" title={staffWords.suspendedTitle}>
          <p className={styles.line}>{staffWords.suspendedBody}</p>
        </Banner>
      )}
      <p className={styles.intro}>{staffWords.identity}</p>
      <ConversationView source={source} now={now} />
    </div>
  );
}

/** One dealer's conversation page, for an id that is a tenant id. */
function DealerChatLoader({ tenantId }: { tenantId: string }) {
  const { tenant, result } = useDealer(tenantId);
  if (tenant !== undefined) return <DealerChat tenant={tenant} />;
  const error = result.error;
  if (error instanceof ApiError && error.status === 404) return <NotFoundPage />;
  if (result.isPending || (error instanceof ApiError && error.status === 401)) return <DealerLoading />;
  return (
    <DealerFailed
      error={error}
      onRetry={() => {
        void result.refetch();
      }}
    />
  );
}

/**
 * A dealership's support conversation as staff see it (`/chats/{dealer}`, chat plan Task 9; design 5.2, C14). An address whose id is not
 * a tenant id gets the not-found page without a request; the dealer is read first (`GET /ops/tenants/{id}`, shared with the dealer's
 * page), and an unknown one gets the not-found page too, before anything of chat is read. A dealer that never wrote has no inbox row:
 * the name and status come from that read.
 *
 * Header: breadcrumb "Dealer chat / {name}", the name, a link to the dealer's page, the account pill and, while the dealer waits,
 * "Waiting since {time}" (from the inbox the menu already reads). A Suspended dealer: staff can write, and the page says its users see
 * replies only once it is reactivated. A Closed dealer: the conversation replaces the text box with its closed line. Then the shared
 * conversation view over `staffSupportSource`: dealership users by name, other staff by sign-in address, the viewer as "You"; it follows
 * this dealer's `support` nudges only. Reading marks nothing: "Waiting" clears when a staff member replies.
 */
export function DealerChatPage() {
  const { tenantId } = useParams();
  if (!isTenantId(tenantId)) return <NotFoundPage />;
  const id = tenantId.toLowerCase();
  return <DealerChatLoader key={id} tenantId={id} />;
}
