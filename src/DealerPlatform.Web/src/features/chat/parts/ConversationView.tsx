import { useEffect, useRef, useState } from "react";
import { ApiError } from "../../../api/problem";
import { ErrorState, Spinner } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import type { RandomFill } from "../../../app/newUuid";
import type { ConversationSource } from "../chatQueries";
import { chatWords } from "../chatWords";
import { Composer } from "./Composer";
import styles from "./ConversationView.module.css";
import { MessageList } from "./MessageList";
import { useOnScreen } from "./onScreen";
import { useConversation } from "./useConversation";

export interface ConversationViewProps {
  source: ConversationSource;
  /** The clock (inject `systemNow`); tests pass a fixed one. */
  now: () => Date;
  /** For tests: the random source of client message ids. */
  random?: RandomFill;
}

/** Not found, or no longer the viewer's to read: trying again would not help. */
const isGone = (error: unknown) => error instanceof ApiError && (error.status === 404 || error.status === 403);

/** Arrival lines kept in the announcer (older ones are dropped; each new line is a new node, so a repeat is announced again). */
const keptLines = 5;

/**
 * One conversation, for the dealership area and the staff pages alike: the message list and the text box, over a `ConversationSource`.
 * Loading, failed and empty states; a message from someone else that arrives after the first load is announced politely by sender only
 * ("New message from {name}"), never its text, and focus never moves for it. Where writing is not allowed (an inactive colleague, a
 * Closed dealer, a refused send) a line replaces the text box.
 */
export function ConversationView(props: ConversationViewProps) {
  // Everything held for one conversation (the read marker asked for, a refusal, a failed attempt and its client id, the text typed,
  // the arrivals heard) starts afresh for another: the same element may be given a new source.
  return <OneConversation key={JSON.stringify(props.source.key)} {...props} />;
}

function OneConversation({ source, now, random }: ConversationViewProps) {
  const [newest, setNewest] = useState<HTMLLIElement | null>(null);
  const newestOnScreen = useOnScreen(newest);
  const conversation = useConversation(source, { newestOnScreen, random });
  const { data, query } = conversation;
  const earlierButton = useRef<HTMLButtonElement>(null);
  const start = useRef<HTMLParagraphElement>(null);
  const focusStart = useRef(false);

  // Arrivals, judged while rendering: the highest sequence heard so far, and the lines said. The starting point is the first read that
  // completes after this view mounted, not what the cache held on arrival: a conversation reopened with a warm cache would otherwise
  // announce, on that read, messages the shell already announced while the person was elsewhere (or that were there before they came).
  const [heard, setHeard] = useState<{ upTo: number | undefined; lines: { id: number; text: string }[] }>({ upTo: undefined, lines: [] });
  const firstReadDone = query.isFetchedAfterMount && !query.isFetching && query.status === "success";
  if (data !== undefined) {
    const highest = data.items.at(-1)?.seq ?? 0;
    if (heard.upTo === undefined) {
      if (firstReadDone) setHeard({ upTo: highest, lines: [] });
    } else if (highest > heard.upTo) {
      const from = heard.upTo;
      const fresh = data.items.filter((i) => i.seq > from && !i.mine);
      const text = fresh.length === 1 ? chatWords.newMessageFrom(fresh[0]?.sender ?? "") : chatWords.newMessages(fresh.length);
      setHeard({ upTo: highest, lines: fresh.length === 0 ? heard.lines : [...heard.lines.slice(1 - keptLines), { id: highest, text }] });
    }
  }

  const hasEarlier = data?.hasEarlier ?? false;
  const lowest = data?.items[0]?.seq;
  const earlierFailed = conversation.earlier.failed;
  // After a "Show earlier messages" read (the lowest message changed, or the read failed): focus moves only if the button is gone.
  useEffect(() => {
    if (!focusStart.current) return;
    focusStart.current = false;
    if (!hasEarlier && !earlierFailed) start.current?.focus();
  }, [hasEarlier, lowest, earlierFailed]);

  const showEarlier = () => {
    if (conversation.earlier.loading) return;
    // Only the person's own click moves focus, and only when the button it was on goes away (nothing earlier is left).
    focusStart.current = earlierButton.current !== null && document.activeElement === earlierButton.current;
    void conversation.loadEarlier();
  };

  const announcer = (
    <div aria-live="polite" className={shared.visuallyHidden} data-testid="chat-arrivals">
      {heard.lines.map((line) => (
        <p key={line.id}>{line.text}</p>
      ))}
    </div>
  );

  if (data === undefined) {
    return (
      <div className={styles.view}>
        {query.isError && isGone(query.error) ? (
          <ErrorState title={chatWords.gone} />
        ) : query.isError ? (
          <ErrorState title={chatWords.loadFailed} detail={chatWords.loadFailedDetail(query.error)} onRetry={() => void query.refetch()} />
        ) : (
          <Spinner label={chatWords.loading} showLabel />
        )}
        {announcer}
      </div>
    );
  }

  const blocked = data.closed
    ? chatWords.closed
    : conversation.refused
      ? chatWords.cannotReceive
      : source.canWrite
        ? undefined
        : (source.closedLine ?? chatWords.readOnly);

  return (
    <div className={styles.view}>
      <MessageList
        items={data.items}
        pending={conversation.pending}
        now={now}
        hasEarlier={data.hasEarlier}
        loadingEarlier={conversation.earlier.loading}
        earlierFailed={conversation.earlier.failed}
        onShowEarlier={showEarlier}
        earlierButtonRef={earlierButton}
        startRef={start}
        newestRef={setNewest}
        emptyLine={source.emptyLine ?? chatWords.empty(source.voice)}
      />
      <Composer
        voice={source.voice}
        attempt={conversation.attempt}
        offered={conversation.offered}
        onTakeOffered={conversation.takeOffered}
        onSend={conversation.send}
        onEdited={conversation.dropFailure}
        blocked={blocked}
      />
      {announcer}
    </div>
  );
}
