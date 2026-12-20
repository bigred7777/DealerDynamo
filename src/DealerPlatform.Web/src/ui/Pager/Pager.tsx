import { useEffect, useRef } from "react";
import { Button } from "../Button/Button";
import styles from "./Pager.module.css";

export interface PagerProps {
  /** The page shown, counted from 1. Pass the answer's `page` (not the one just asked for), so the words change when the rows do. */
  page: number;
  pageSize: number;
  /** How many there are in all: the answer's `total`. */
  total: number;
  /** Asked for the page to show next. The caller reads it and passes it back as `page` once it has arrived. */
  onPage: (page: number) => void;
  /** Names the navigation landmark; unique on the page, for example "Lead pages". */
  label: string;
  /** A page is being read: both buttons are unavailable (they keep focus) and the words stay as they are. Default false. */
  busy?: boolean | undefined;
}

/**
 * Paging for a list answered in pages (`page`, `pageSize`, `total`): a navigation landmark holding "Showing 26 to 50 of 112" and the
 * Previous and Next buttons, disabled at either end. Nothing at all when everything fits on one page.
 *
 * The words are a status region, present from the start, so a change of page is announced once the new page has arrived and the first
 * load says nothing; the list itself does not announce page changes again. Focus stays on the pressed button; when that button turns
 * disabled at an end (a disabled button drops focus), focus moves to the other one.
 *
 * A page past the end (rows removed since) shows the last page's range and Previous steps back inside the list; the caller should
 * correct its page when an answer comes back empty with a total, as the dealer list does.
 */
export function Pager({ page, pageSize, total, onPage, label, busy = false }: PagerProps) {
  const previousRef = useRef<HTMLButtonElement>(null);
  const nextRef = useRef<HTMLButtonElement>(null);
  /** Which button takes focus when the page asked for arrives at an end. */
  const pendingFocus = useRef<"previous" | "next" | undefined>(undefined);

  const lastPage = Math.max(1, Math.ceil(total / Math.max(1, pageSize)));
  const shown = Math.min(Math.max(1, page), lastPage);
  const atStart = page <= 1;
  const atEnd = page >= lastPage;

  useEffect(() => {
    const target = pendingFocus.current === "previous" ? previousRef.current : pendingFocus.current === "next" ? nextRef.current : null;
    if (target === null) return;
    // Once only, and only when the hand-over is needed: a pending focus must not jump later, on some unrelated change.
    pendingFocus.current = undefined;
    if (!target.disabled) target.focus();
  }, [atStart, atEnd]);

  if (total <= pageSize) return null;

  const first = (shown - 1) * pageSize + 1;
  const last = Math.min(shown * pageSize, total);

  const goTo = (target: number) => {
    if (busy) return;
    pendingFocus.current = target >= lastPage ? "previous" : target <= 1 ? "next" : undefined;
    onPage(target);
  };

  return (
    <nav aria-label={label} className={styles.pager}>
      <p role="status" className={styles.range}>
        {`Showing ${String(first)} to ${String(last)} of ${String(total)}`}
      </p>
      <div className={styles.buttons}>
        <Button
          ref={previousRef}
          variant="secondary"
          disabled={atStart}
          aria-disabled={busy ? true : undefined}
          onClick={() => {
            goTo(shown - 1);
          }}
        >
          Previous
        </Button>
        <Button
          ref={nextRef}
          variant="secondary"
          disabled={atEnd}
          aria-disabled={busy ? true : undefined}
          onClick={() => {
            goTo(page + 1);
          }}
        >
          Next
        </Button>
      </div>
    </nav>
  );
}
