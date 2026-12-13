import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useMemo } from "react";
import { Link } from "react-router";
import { readApi } from "../../../api/client";
import { ApiError, toApiError } from "../../../api/problem";
import { paths } from "../../../app/paths";
import { EmptyState, ErrorState, Spinner } from "../../../ui";
import { chatKeys, dealerThreadSource, useChatSummary } from "../chatQueries";
import { chatWords } from "../chatWords";
import { ConversationView } from "../parts/ConversationView";
import { ChatPageHeader } from "./ChatPageHeader";
import styles from "./ChatPages.module.css";
import { useOpenConversation } from "./chatShellContext";
import { useChatTiming } from "./chatTiming";
import { dealerWords } from "./dealerWords";

/**
 * `/chat/support`: the dealership's conversation with DealerDynamo, for users with `chat.support` (the unread summary says so: its
 * support count is null without it). Without it the page says the conversation is not available and asks for nothing more: the support
 * thread is never requested. With it, `GET /api/chat/support` finds or makes the conversation; a 403 there (the permission removed
 * meanwhile) says the same and reads the summary again, which takes the menu entry away.
 */
export function SupportPage() {
  const { now } = useChatTiming();
  const queryClient = useQueryClient();
  const summary = useChatSummary();
  // Ask for the thread when the summary says yes, or could not say (the server decides then).
  const ask = summary.data !== undefined ? summary.data.supportUnread !== null : summary.isError;
  const thread = useQuery({
    queryKey: chatKeys.support,
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/api/chat/support", { signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    enabled: ask,
    staleTime: 60_000,
  });
  const refused = thread.isError && thread.error instanceof ApiError && thread.error.status === 403;
  useEffect(() => {
    if (refused) void queryClient.invalidateQueries({ queryKey: chatKeys.summary, exact: true });
  }, [refused, queryClient]);

  const threadId = thread.data?.id.toLowerCase();
  const source = useMemo(() => (threadId === undefined ? undefined : dealerThreadSource(threadId)), [threadId]);
  const unavailable = refused || (summary.data !== undefined && summary.data.supportUnread === null);
  // Open from the start (unless not available), so a message arriving while the conversation is read is not counted by the shell too.
  useOpenConversation(unavailable ? undefined : "support");
  return (
    <div className={styles.page}>
      <ChatPageHeader title={dealerWords.support} />
      {unavailable ? (
        <EmptyState title={dealerWords.supportUnavailable}>
          <p>{dealerWords.supportUnavailableDetail}</p>
          <p>
            <Link to={paths.chat.home}>{dealerWords.backToColleagues}</Link>
          </p>
        </EmptyState>
      ) : source !== undefined ? (
        <>
          <p className={styles.intro}>{dealerWords.supportIntro}</p>
          <ConversationView source={source} now={now} />
        </>
      ) : thread.isError ? (
        <ErrorState title={chatWords.loadFailed} detail={chatWords.loadFailedDetail(thread.error)} onRetry={() => void thread.refetch()} />
      ) : (
        <Spinner label={summary.data === undefined ? dealerWords.checking : chatWords.loading} showLabel />
      )}
    </div>
  );
}

