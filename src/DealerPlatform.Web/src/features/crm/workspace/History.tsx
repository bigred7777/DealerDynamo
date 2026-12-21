import { useEffect, useId, useRef, useState } from "react";
import { Button, ErrorState, Pill, Spinner } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { crmErrorMessage } from "../crmProblems";
import { formatStoreDateTime } from "../crmTime";
import { Composer } from "./Composer";
import { emailBodyAsText } from "./emailText";
import { historyItems, type HistoryEntry } from "./historyItems";
import { LogButtons } from "./LogActivityDialog";
import { useWorkspace } from "./workspaceContext";
import { useTimeline } from "./workspaceQueries";
import { workspaceWords } from "./workspaceWords";
import styles from "./History.module.css";

const words = workspaceWords.history;

const stateTone = { Queued: "neutral", Sent: "info", Delivered: "good", NotSent: "bad" } as const;

function Entry({ entry, zone }: { entry: HistoryEntry; zone: string }) {
  const when = formatStoreDateTime(entry.at, zone);
  if (entry.kind === "message") {
    return (
      <li className={entry.direction === "Inbound" ? styles.inbound : styles.outbound}>
        <div className={styles.top}>
          {/* Focusable by script only: focus comes here after "Show earlier" goes. */}
          <h3 tabIndex={-1} className={styles.title}>
            {words.message(entry.channel, entry.direction)}
          </h3>
          <time dateTime={entry.at} className={styles.when}>
            {when}
          </time>
          {entry.state !== undefined && <Pill tone={stateTone[entry.state]}>{words.states[entry.state]}</Pill>}
        </div>
        {entry.failure !== undefined && <p className={styles.line}>{entry.failure}</p>}
        {entry.later !== undefined && <p className={styles.line}>{entry.later}</p>}
        {entry.subject !== null && entry.subject !== "" && <p className={styles.line}>{words.subject(entry.subject)}</p>}
        {/* Text only: an outbound email's HTML is read as text from an inert parse, never put into the page as HTML. */}
        <p dir="auto" className={styles.body}>
          {entry.html ? emailBodyAsText(entry.body) : entry.body}
        </p>
        {entry.by !== undefined && <p className={styles.muted}>{entry.state === "NotSent" ? words.loggedBy(entry.by) : words.sentBy(entry.by)}</p>}
      </li>
    );
  }
  return (
    <li className={styles.event}>
      <div className={styles.top}>
        <h3 tabIndex={-1} className={styles.title}>
          {entry.title}
        </h3>
        <time dateTime={entry.at} className={styles.when}>
          {when}
        </time>
      </div>
      {entry.lines.map((line) => (
        <p key={line} className={styles.line}>
          {line}
        </p>
      ))}
      {entry.body !== undefined && entry.body !== "" && (
        <p dir="auto" className={styles.body}>
          {entry.body}
        </p>
      )}
      {entry.by !== undefined && <p className={styles.muted}>{words.loggedBy(entry.by)}</p>}
    </li>
  );
}

/**
 * The customer's history (design 5.3): one list, newest first, of messages in both directions and everything logged, in pages ("Show
 * earlier"). A message says its channel, direction and what happened to it, a failure its reason in words. A customer's reply pushed
 * while the list is open (Task 9) appears at the top and is announced in a few fixed words, never with its text. Times are in the
 * acting store's zone.
 */
export function History({ shown = true }: { shown?: boolean } = {}) {
  const { customer, zone } = useWorkspace();
  const { openHistories } = useCrmArea();
  const headingId = useId();
  // While this history is on screen (its tab selected), a reply from this customer is announced here, not also by a toast (useCrmLive).
  // A hidden tab stays mounted: then the toast shows as usual (Task 12 review I2).
  useEffect(() => (shown ? openHistories.add(customer.id) : undefined), [openHistories, customer.id, shown]);
  const timeline = useTimeline(customer.id);
  const items = timeline.data?.pages.flatMap((page) => page.items) ?? [];
  const entries = historyItems(items);

  // A reply that arrives while the list is open is announced (not the first read, not a page of earlier history).
  // Each announcement is a new node in the status region (`n` is its key), so a second reply with the same words is announced again.
  const [news, setNews] = useState({ text: "", n: 0 });
  const [seen, setSeen] = useState<ReadonlySet<string> | undefined>(undefined);
  const newestIds = entries.map((e) => e.id).join(",");
  const [seenFor, setSeenFor] = useState("");
  if (timeline.data !== undefined && seenFor !== newestIds) {
    setSeenFor(newestIds);
    const now = new Set(entries.map((e) => e.id));
    if (seen !== undefined) {
      const fresh = entries.find((e) => !seen.has(e.id) && e.kind === "message" && e.direction === "Inbound");
      if (fresh !== undefined && fresh.kind === "message" && entries.indexOf(fresh) === 0) {
        setNews((before) => ({ text: words.newReply(fresh.channel), n: before.n + 1 }));
      }
    }
    setSeen(now);
  }

  // "Show earlier": focus stays on the button; when it goes (the last page), focus moves to the first row it brought.
  const listRef = useRef<HTMLOListElement>(null);
  const firstNew = useRef<number | undefined>(undefined);
  const showEarlier = () => {
    firstNew.current = entries.length;
    void timeline.fetchNextPage();
  };
  const hasMore = timeline.hasNextPage;
  useEffect(() => {
    const index = firstNew.current;
    if (index === undefined || hasMore || timeline.isFetchingNextPage) return;
    firstNew.current = undefined;
    listRef.current?.children.item(index)?.querySelector<HTMLElement>("h3")?.focus();
  }, [hasMore, timeline.isFetchingNextPage]);

  let body;
  if (timeline.data === undefined) {
    body = timeline.isError ? (
      <ErrorState title={words.failed} detail={crmErrorMessage(timeline.error)} onRetry={() => void timeline.refetch()} />
    ) : (
      <Spinner label={words.loading} showLabel />
    );
  } else if (entries.length === 0) {
    body = <p className={styles.muted}>{words.empty}</p>;
  } else {
    body = (
      <>
        <ol ref={listRef} aria-labelledby={headingId} className={styles.list}>
          {entries.map((entry) => (
            <Entry key={entry.id} entry={entry} zone={zone} />
          ))}
        </ol>
        {timeline.isFetchNextPageError && <p className={styles.line}>{words.earlierFailed}</p>}
        {hasMore && (
          <div>
            <Button variant="secondary" busy={timeline.isFetchingNextPage} onClick={showEarlier}>
              {words.showEarlier}
            </Button>
          </div>
        )}
      </>
    );
  }

  return (
    <section aria-labelledby={headingId} className={styles.history}>
      <h2 id={headingId} className={styles.heading}>
        {words.heading}
      </h2>
      <p role="status" className={styles.news} data-testid="history-news">
        {news.text !== "" && <span key={news.n}>{news.text}</span>}
      </p>
      {body}
    </section>
  );
}

/**
 * The History tab (design 5.3): writing to the customer above the history, when the person may write from the acting store; else a
 * line saying why (and, on the customer page, that another of their stores would let them). Then logging a call, note or visit.
 */
export function HistoryPanel({ shown = true }: { shown?: boolean } = {}) {
  const ws = useWorkspace();
  const { me } = useCrmArea();
  const elsewhere =
    ws.pageLeadId === undefined &&
    me.rooftops.some((s) => s.rooftopId.toLowerCase() !== ws.actingStoreId.toLowerCase() && s.permissions.includes("lead.write"));
  return (
    <div className={styles.panel}>
      {ws.canWrite ? (
        <Composer />
      ) : (
        <div className={styles.noAccess}>
          <p className={styles.line}>{workspaceWords.composer.noAccess(ws.actingStoreName)}</p>
          {elsewhere && <p className={styles.line}>{workspaceWords.composer.otherStore}</p>}
        </div>
      )}
      <LogButtons />
      <History shown={shown} />
    </div>
  );
}
