import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Link, useParams } from "react-router";
import { ApiError, reasonCodeOf, toApiError } from "../../../api/problem";
import { useAppMutation } from "../../../api/useAppMutation";
import { NotFoundPage } from "../../../app/NotFoundPage";
import { isUserId, paths } from "../../../app/paths";
import { ErrorState, Spinner } from "../../../ui";
import { dealerThreadSource, useColleagues } from "../chatQueries";
import { chatWords } from "../chatWords";
import { ConversationView } from "../parts/ConversationView";
import { StatusDot } from "../parts/StatusDot";
import { ChatPageHeader } from "./ChatPageHeader";
import styles from "./ChatPages.module.css";
import { useOpenConversation } from "./chatShellContext";
import { never, useChatTiming } from "./chatTiming";
import { dealerWords } from "./dealerWords";

/**
 * `/chat/colleagues/{userId}`: the conversation with one colleague. Only the user id is in the address; the page finds the colleague in
 * the colleague list (read again once if they are not in it). Each colleague gets a fresh page (keyed by the id).
 */
export function DirectPage() {
  const { userId } = useParams();
  if (!isUserId(userId)) return <NotFoundPage />;
  const id = userId.toLowerCase();
  return <Direct key={id} userId={id} />;
}

const breadcrumbFor = (name: string) => [{ label: dealerWords.colleagues, to: paths.chat.home }, { label: name }];

const backLink = (
  <p>
    <Link to={paths.chat.home}>{dealerWords.backToColleagues}</Link>
  </p>
);

/**
 * - An active colleague: `PUT /api/chat/direct/{userId}` once (finds or makes the conversation; the same answer however often it is
 *   sent), then the conversation. While it runs, "Opening your conversation"; refused 404, "not found"; 409 (no longer active
 *   meanwhile), the list is read again and the page follows it; any other failure, "Try again".
 * - A colleague who is no longer active: their conversation by its thread id from the list, read only, with no request to open it.
 * - Not in the list: "not found", with no request to open anything.
 */
function Direct({ userId }: { userId: string }) {
  const { now } = useChatTiming();
  const colleagues = useColleagues({ every: never });
  const colleague = colleagues.data?.find((c) => c.userId.toLowerCase() === userId);
  const [rechecked, setRechecked] = useState(false);
  const { refetch } = colleagues;
  const listed = colleagues.data !== undefined;
  const missing = listed && colleague === undefined;
  useEffect(() => {
    if (!missing || rechecked) return;
    void refetch().finally(() => {
      setRechecked(true);
    });
  }, [missing, rechecked, refetch]);

  const open = useAppMutation({
    mutationFn: async (id: string, { api }) => {
      const { data, error, response } = await api.PUT("/api/chat/direct/{userId}", { params: { path: { userId: id } } });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
  });
  const { mutate: openNow, reset } = open;
  const asked = useRef(false);
  const active = colleague?.active === true;
  useEffect(() => {
    if (!active || asked.current) return;
    asked.current = true;
    openNow(userId, {
      onError: (error) => {
        if (error instanceof ApiError && (error.status === 404 || (error.status === 409 && reasonCodeOf(error) === "chat-user-disabled"))) {
          void refetch();
        }
      },
    });
  }, [active, openNow, refetch, userId]);

  const listedThread = colleague?.threadId?.toLowerCase();
  const threadId = colleague === undefined ? undefined : colleague.active ? open.data?.id.toLowerCase() : listedThread;
  const name = colleague?.displayName;
  // Known as open as early as possible (from the list when a conversation exists), so the shell never counts or announces its messages.
  useOpenConversation(listedThread ?? threadId);

  const notFoundError = open.error instanceof ApiError && open.error.status === 404;
  const notFound = (missing && rechecked) || (colleague !== undefined && !colleague.active && colleague.threadId === null) || notFoundError;
  const shown = notFound || colleague === undefined || name === undefined ? undefined : { colleague, name };
  const title = notFound ? dealerWords.colleagueNotFound : (shown?.name ?? dealerWords.conversation);

  let body: ReactNode;
  if (notFound) {
    body = (
      <div>
        <p>{dealerWords.colleagueNotFoundDetail}</p>
        {backLink}
      </div>
    );
  } else if (shown === undefined) {
    body =
      colleagues.isError && !listed ? (
        <ErrorState title={chatWords.colleaguesFailed} detail={chatWords.loadFailedDetail(colleagues.error)} onRetry={() => void refetch()} />
      ) : (
        <Spinner label={dealerWords.loadingColleagues} showLabel />
      );
  } else if (threadId !== undefined) {
    body = <Conversation threadId={threadId} canWrite={shown.colleague.active} name={shown.name} now={now} />;
  } else if (open.isError && shown.colleague.active) {
    body = (
      <ErrorState
        title={dealerWords.openFailed}
        detail={chatWords.loadFailedDetail(open.error)}
        onRetry={() => {
          reset();
          openNow(userId);
        }}
      />
    );
  } else {
    body = <Spinner label={dealerWords.opening} showLabel />;
  }

  // One heading element in every state (loading, not found, the conversation), so focus given to it on arrival stays on it.
  return (
    <div className={styles.page}>
      <div>
        <ChatPageHeader title={title} breadcrumb={breadcrumbFor(title)} />
        {shown !== undefined && (
          <p className={styles.status}>
            {shown.colleague.active ? <StatusDot status={shown.colleague.status} /> : <span className={styles.inactive}>{dealerWords.noLongerActive}</span>}
          </p>
        )}
      </div>
      {body}
    </div>
  );
}


/** The conversation itself, over a source made once per thread (an inactive colleague's read only, with its line). */
function Conversation({ threadId, canWrite, name, now }: { threadId: string; canWrite: boolean; name: string; now: () => Date }) {
  const source = useMemo(
    () => dealerThreadSource(threadId, canWrite ? {} : { canWrite: false, closedLine: chatWords.inactiveColleague(name) }),
    [threadId, canWrite, name],
  );
  return <ConversationView source={source} now={now} />;
}
