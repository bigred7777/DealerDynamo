import { useEffect, useId, useRef, useState } from "react";
import { formatInstant } from "../../../app/dates";
import { Button, Spinner } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { useAdminArea } from "../area/AdminAreaContext";
import { useAdminOverview } from "../area/useAdminOverview";
import { useAdminQuery } from "../area/useAdminQuery";
import { ReadFailed } from "../ReadFailed";
import styles from "./HistoryPage.module.css";
import { historySentence, type HistoryEntry } from "./historyWords";

/** The first read: the server's default page. */
export const firstTake = 50;
/** "Show more": the server's maximum. There is no total and no way past it. */
export const moreTake = 200;

/**
 * The changes made to the dealer's account (`/admin/history`, and `/view-as/:tenantId/history` for staff), read-only: the latest 50,
 * newest first, one sentence each (`historySentence`) with its time in the viewer's zone. "Show more" reads up to 200 in one request,
 * keeping the 50 on screen while it reads (a second query, enabled on the click: the area's reads take no placeholder data), then moves
 * focus to the first new entry, or to the line saying there is nothing older (answering the person's own click). "Refresh" re-reads only
 * the list on screen. Reads: the history and the overview (store names) once per visit in dealer mode; view-as keeps the area's five
 * minutes, each read one audited request. Never polled. The shell renders the h1; the page starts at h2.
 */
export function HistoryPage() {
  const area = useAdminArea();
  // Dealer mode: nothing kept after the page closes, so each visit reads. View-as: the hook's five minutes (each read is audited).
  const perVisit = area.mode === "dealer" ? { gcTime: 0 } : {};
  const overview = useAdminOverview();
  const first = useAdminQuery("/api/admin/history", { query: { take: firstTake } }, perVisit);
  /** The last entry on screen when "Show more" was pressed; undefined until it is pressed on this visit. */
  const [anchor, setAnchor] = useState<HistoryEntry | undefined>(undefined);
  const showMore = anchor !== undefined;
  const more = useAdminQuery("/api/admin/history", { query: { take: moreTake } }, { ...perVisit, enabled: showMore });
  const [announcement, setAnnouncement] = useState("");
  const headingId = useId();
  const listRef = useRef<HTMLOListElement>(null);
  const statusRef = useRef<HTMLParagraphElement>(null);
  /** Set when "Show more" is pressed, until its answer has been given focus. */
  const awaiting = useRef(false);

  // Only after the click on this visit: in view-as mode the 200 answer stays cached for five minutes (a disabled query still returns it),
  // so a revisit starts again at 50 and a second click is served from the cache without a new (audited) read.
  const moreData = showMore ? more.data : undefined;
  const firstCount = first.data?.length ?? 0;
  const shown = moreData !== undefined ? more : first;
  // Where the entries not yet seen start in the larger answer: after the last entry shown at the click, found by its fields (a change made
  // meanwhile pushes it down; it is never earlier than where it was). Not found: by count.
  const newStart = moreData === undefined ? undefined : startOfNew(moreData, anchor, firstCount);
  const nothingOlder = moreData !== undefined && newStart !== undefined && newStart >= moreData.length;

  useEffect(() => {
    if (!awaiting.current || more.isFetching) return;
    if (moreData === undefined) {
      // The read failed: the button stays where it was, with the person's focus on it.
      if (more.isError) awaiting.current = false;
      return;
    }
    awaiting.current = false;
    const target = nothingOlder || newStart === undefined ? statusRef.current : listRef.current?.children.item(newStart);
    if (target instanceof HTMLElement) target.focus();
  }, [moreData, newStart, nothingOlder, more.isFetching, more.isError]);

  const onShowMore = () => {
    if (more.isFetching) return;
    // The live region then says only this read's failure, if it fails.
    setAnnouncement("");
    awaiting.current = true;
    if (showMore) void more.refetch();
    else setAnchor(first.data?.at(-1));
  };

  const refresh = () => {
    if (shown.isFetching) return;
    setAnnouncement("");
    void shown.refetch().then((result) => {
      setAnnouncement(result.isSuccess ? "Refreshed" : "Your history could not be refreshed");
    });
  };

  if (overview.data === undefined || first.data === undefined) {
    const failed = overview.data === undefined && overview.isError ? overview : first.data === undefined && first.isError ? first : undefined;
    if (failed !== undefined) return <ReadFailed title="Your history could not be loaded" error={failed.error} onRetry={() => void failed.refetch()} />;
    return <Spinner label="Loading your history" showLabel />;
  }

  const rows = shown.data ?? first.data;
  const stores = overview.data.rooftops;
  const refreshFailed = shown.isError && !shown.isFetching && shown.data !== undefined;
  const moreFailed = showMore && moreData === undefined && more.isError && !more.isFetching;
  const mayHaveMore = moreData === undefined && firstCount >= firstTake;
  const capped = moreData !== undefined && moreData.length >= moreTake;

  return (
    <div className={styles.page}>
      <div className={styles.toolbar}>
        <Button variant="secondary" busy={shown.isFetching} onClick={refresh}>
          Refresh
        </Button>
        {/* Refresh's outcome, or a failed "Show more" (its note below is outside any live region). */}
        <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
          {announcement !== "" ? announcement : moreFailed ? "Older changes could not be loaded" : ""}
        </span>
      </div>
      <section className={styles.history} aria-labelledby={headingId}>
        <h2 id={headingId} className={styles.heading}>
          Changes to your account
        </h2>
        {refreshFailed && <p className={styles.note}>Your history could not be refreshed. What you see is from the last read.</p>}
        {rows.length === 0 ? (
          <p className={styles.note}>Nothing has been recorded yet.</p>
        ) : (
          <ol ref={listRef} className={styles.list}>
            {rows.map((row, index) => (
              // Rows carry no id; the position and time are stable for one answer.
              // Only the first new entry can take focus (by script, after "Show more"); none is in the Tab order.
              <li key={`${String(index)}-${row.at}`} tabIndex={index === newStart ? -1 : undefined} className={styles.entry}>
                <p className={styles.sentence}>{historySentence(row, stores)}</p>
                <time dateTime={row.at} className={styles.time}>
                  {formatInstant(row.at) || row.at}
                </time>
              </li>
            ))}
          </ol>
        )}
        {moreFailed && <p className={styles.note}>Older changes could not be loaded. Try Show more again.</p>}
        {nothingOlder && (
          <p ref={statusRef} tabIndex={-1} className={styles.note}>
            There are no older changes.
          </p>
        )}
        {capped && <p className={styles.note}>Only the latest 200 changes are shown here.</p>}
        {mayHaveMore && (
          <div>
            <Button variant="secondary" busy={more.isFetching} onClick={onShowMore}>
              Show more
            </Button>
          </div>
        )}
        <p className={styles.footnote}>
          Only what changed and who changed it is shown here, not the values of settings or keys. When a view by DealerDynamo staff runs out by itself, it has no
          entry.
        </p>
      </section>
    </div>
  );
}

const sameEntry = (a: HistoryEntry, b: HistoryEntry) =>
  a.at === b.at &&
  a.action === b.action &&
  a.actor === b.actor &&
  a.what === b.what &&
  a.settingKey === b.settingKey &&
  a.rooftopId === b.rooftopId &&
  a.person?.personId === b.person?.personId;

/** The index of the first entry of `rows` after `anchor`, searched from where it was (`count - 1`) onward; by count if it is not found. */
function startOfNew(rows: readonly HistoryEntry[], anchor: HistoryEntry | undefined, count: number): number {
  if (anchor === undefined) return count;
  const from = Math.max(count - 1, 0);
  const found = rows.findIndex((row, index) => index >= from && sameEntry(row, anchor));
  return found === -1 ? count : found + 1;
}
