import { useId, useLayoutEffect, useRef, type Ref } from "react";
import { Button } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { groupByDay, isAtBottom, nextScrollTop, timeLabel, type ChatItem } from "../chatModel";
import { chatWords } from "../chatWords";
import styles from "./MessageList.module.css";

export interface MessageListProps {
  items: readonly ChatItem[];
  /** The viewer's message being sent, shown last until its stored copy is in `items`. */
  pending: { clientMessageId: string; body: string } | undefined;
  now: () => Date;
  hasEarlier: boolean;
  loadingEarlier: boolean;
  earlierFailed: boolean;
  onShowEarlier: () => void;
  earlierButtonRef: Ref<HTMLButtonElement>;
  startRef: Ref<HTMLParagraphElement>;
  /** Attached to the newest stored message, for the read marker. */
  newestRef: Ref<HTMLLIElement>;
  emptyLine: string;
}

/**
 * The messages, oldest to newest, grouped by local day ("Today", "Yesterday", "9 Dec 2026"), each with its sender and time. The list is a
 * `role="log"` region with automatic announcements off (message text is never read out by itself, and earlier messages loaded above
 * are not new); the conversation view announces arrivals by sender only. It is focusable, so keyboard users can scroll it. It stays at
 * the bottom only when it was there (always after the viewer's own send) and keeps its place when earlier messages load above.
 */
export function MessageList(props: MessageListProps) {
  const { items, pending, now, hasEarlier, loadingEarlier, earlierFailed, onShowEarlier, earlierButtonRef, startRef, newestRef, emptyLine } = props;
  const headingId = useId();
  const scroller = useRef<HTMLDivElement>(null);
  const first = items[0]?.seq ?? 0;
  const last = items.at(-1)?.seq ?? 0;
  const lastItem = items.at(-1);
  // Starts as an empty list at its end, so the messages a conversation opens with count as new ones arriving there: it opens at its
  // newest message (a list mounted with its messages already loaded would otherwise stay at the top).
  const previous = useRef({ first: 0, last: 0, height: 0, top: 0, atBottom: true, pending: undefined as string | undefined });

  useLayoutEffect(() => {
    const element = scroller.current;
    if (element === null) return;
    const before = previous.current;
    const ownArrived = (lastItem?.mine === true && last > before.last) || (pending !== undefined && pending.clientMessageId !== before.pending);
    const change =
      before.first !== 0 && first < before.first ? "prepended" : ownArrived ? "own" : last > before.last || pending?.clientMessageId !== before.pending ? "appended" : "none";
    const top = nextScrollTop({ change, wasAtBottom: before.atBottom, prevHeight: before.height, newHeight: element.scrollHeight, prevTop: before.top });
    if (top !== undefined) element.scrollTop = top;
    previous.current = {
      first,
      last,
      height: element.scrollHeight,
      top: element.scrollTop,
      atBottom: isAtBottom(element),
      pending: pending?.clientMessageId,
    };
  }, [first, last, lastItem, pending]);

  const onScroll = () => {
    const element = scroller.current;
    if (element === null) return;
    previous.current = { ...previous.current, top: element.scrollTop, height: element.scrollHeight, atBottom: isAtBottom(element) };
  };

  const groups = groupByDay(items, now);

  return (
    <section className={styles.section} aria-labelledby={headingId}>
      <h2 id={headingId} className={shared.visuallyHidden}>
        {chatWords.messages}
      </h2>
      {/* A scrollable region must be reachable by keyboard (WCAG 2.1.1). Announcements off: arrivals are announced by sender only. */}
      {/* eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex */}
      <div ref={scroller} className={styles.scroller} role="log" aria-live="off" aria-labelledby={headingId} tabIndex={0} onScroll={onScroll}>
        {hasEarlier && (
          <div className={styles.earlier}>
            <Button ref={earlierButtonRef} variant="secondary" busy={loadingEarlier} onClick={onShowEarlier}>
              {chatWords.showEarlier}
            </Button>
            {earlierFailed && <p className={styles.note}>{chatWords.earlierFailed}</p>}
          </div>
        )}
        {!hasEarlier && items.length > 0 && (
          <p ref={startRef} tabIndex={-1} className={styles.note}>
            {chatWords.start}
          </p>
        )}
        {items.length === 0 && pending === undefined && <p className={styles.note}>{emptyLine}</p>}
        {groups.map((group) => (
          <div key={group.key} className={styles.day}>
            <h3 className={styles.dayLabel}>{group.label}</h3>
            <ol className={styles.list}>
              {group.items.map((item) => (
                <li key={item.seq} ref={item.seq === last ? newestRef : undefined} className={item.ours ? styles.ours : styles.theirs}>
                  <p className={styles.meta}>
                    <span className={styles.sender}>{item.sender}</span>{" "}
                    <time dateTime={item.sentAt} className={styles.time}>
                      {timeLabel(item.sentAt)}
                    </time>
                  </p>
                  <p className={styles.body}>{item.body}</p>
                </li>
              ))}
            </ol>
          </div>
        ))}
        {pending !== undefined && (
          <ol className={styles.list}>
            <li className={styles.ours} data-pending="true">
              <p className={styles.meta}>
                <span className={styles.sender}>{chatWords.you}</span> <span className={styles.time}>{chatWords.sending}</span>
              </p>
              <p className={styles.body}>{pending.body}</p>
            </li>
          </ol>
        )}
      </div>
    </section>
  );
}
