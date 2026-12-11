import { useEffect, useId, useRef, useState } from "react";
import { formatInstant } from "../../../app/dates";
import { Button, Spinner } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { useAdminArea } from "../area/AdminAreaContext";
import { useAdminOverview } from "../area/useAdminOverview";
import { useAdminQuery } from "../area/useAdminQuery";
import { ReadFailed } from "../ReadFailed";
import styles from "./HistoryPage.module.css";
import { historySentence } from "./historyWords";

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
  const [showMore, setShowMore] = useState(false);
  const more = useAdminQuery("/api/admin/history", { query: { take: moreTake } }, { ...perVisit, enabled: showMore });
  const [announcement, setAnnouncement] = useState("");
  const headingId = useId();
  const listRef = useRef<HTMLOListElement>(null);
  const statusRef = useRef<HTMLParagraphElement>(null);
  /** How many entries were on screen when "Show more" was pressed, until its answer has been given focus. */
  const awaiting = useRef<number | undefined>(undefined);

  const shown = showMore && more.data !== undefined ? more : first;
  const firstCount = first.data?.length ?? 0;
  const moreCount = more.data?.length;

  useEffect(() => {
    const before = awaiting.current;
    if (before === undefined || more.isFetching) return;
    if (moreCount === undefined) {
      // The read failed: the button stays where it was, with the person's focus on it.
      if (more.isError) awaiting.current = undefined;
      return;
    }
    awaiting.current = undefined;
    const target = moreCount > before ? listRef.current?.children.item(before) : statusRef.current;
    if (target instanceof HTMLElement) target.focus();
  }, [moreCount, more.isFetching, more.isError]);

  const onShowMore = () => {
    if (more.isFetching) return;
    awaiting.current = firstCount;
    if (showMore) void more.refetch();
    else setShowMore(true);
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
  const moreFailed = showMore && more.data === undefined && more.isError && !more.isFetching;
  const mayHaveMore = more.data === undefined && firstCount >= firstTake;
  const nothingOlder = moreCount !== undefined && moreCount <= firstCount;
  const capped = moreCount !== undefined && moreCount >= moreTake;

  return (
    <div className={styles.page}>
      <div className={styles.toolbar}>
        <Button variant="secondary" busy={shown.isFetching} onClick={refresh}>
          Refresh
        </Button>
        <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
          {announcement}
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
              <li key={`${String(index)}-${row.at}`} tabIndex={-1} className={styles.entry}>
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
          Only what changed and who changed it is shown here, not the values. When a view by DealerDynamo staff runs out by itself, it has no
          entry.
        </p>
      </section>
    </div>
  );
}
