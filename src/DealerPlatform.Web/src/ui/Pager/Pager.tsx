import { useEffect, useLayoutEffect, useRef, type FocusEvent } from "react";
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
  /**
   * Where focus goes when the pager disappears (everything fits on one page again, or the list goes) while focus is inside it, so it
   * never drops to the page's top. Default: the page's <main>.
   */
  focusWhenGone?: (() => HTMLElement | null) | undefined;
}

/** The page's <main>, made focusable when it is not already (as the toasts do). */
function mainOf(): HTMLElement | null {
  const main = document.querySelector("main");
  if (main !== null && !main.hasAttribute("tabindex")) main.setAttribute("tabindex", "-1");
  return main;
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
export function Pager({ page, pageSize, total, onPage, label, busy = false, focusWhenGone }: PagerProps) {
  const navRef = useRef<HTMLElement>(null);
  /** Whether focus is inside the pager (a focused element removed with it fires no blur in every browser, so this is kept by hand). */
  const focusInside = useRef(false);
  const whenGone = useRef(focusWhenGone);
  useEffect(() => {
    whenGone.current = focusWhenGone;
  }, [focusWhenGone]);
  const previousRef = useRef<HTMLButtonElement>(null);
  const nextRef = useRef<HTMLButtonElement>(null);
  /** Which button takes focus when the page asked for arrives at an end. */
  const pendingFocus = useRef<"previous" | "next" | undefined>(undefined);

  const lastPage = Math.max(1, Math.ceil(total / Math.max(1, pageSize)));
  const shown = Math.min(Math.max(1, page), lastPage);
  const atStart = page <= 1;
  const atEnd = page >= lastPage;

  // Settled on every change of page and of either end: the hand-over happens only when the button pressed is now disabled, and a
  // hand-over still pending is dropped either way, so it can never jump later on some unrelated change (rows added, then removed).
  useEffect(() => {
    const pending = pendingFocus.current;
    pendingFocus.current = undefined;
    const pressed = pending === "previous" ? nextRef.current : pending === "next" ? previousRef.current : null;
    const target = pending === "previous" ? previousRef.current : pending === "next" ? nextRef.current : null;
    if (pressed === null || target === null) return;
    if (pressed.disabled && !target.disabled) target.focus();
  }, [page, atStart, atEnd]);

  const hidden = total <= pageSize;
  // When the pager goes while it holds focus, focus moves on instead of dropping to the top of the page.
  useLayoutEffect(() => {
    if (hidden) return undefined;
    const nav = navRef.current;
    return () => {
      if (!focusInside.current) return;
      focusInside.current = false;
      const active = document.activeElement;
      const lost = active === null || active === document.body || nav?.contains(active) === true;
      if (!lost) return;
      (whenGone.current?.() ?? mainOf())?.focus();
    };
  }, [hidden]);

  if (hidden) return null;

  const first = (shown - 1) * pageSize + 1;
  const last = Math.min(shown * pageSize, total);

  // Kept on the buttons, the only things in the pager that take focus.
  const tracking = {
    onFocus: () => {
      focusInside.current = true;
    },
    onBlur: (event: FocusEvent<HTMLButtonElement>) => {
      // Focus moved somewhere else on the page. (A blur with nowhere to go may be the pager's own removal: still inside.)
      const to = event.relatedTarget;
      if (to !== null && navRef.current?.contains(to) !== true) focusInside.current = false;
    },
  };

  const goTo = (target: number) => {
    if (busy) return;
    pendingFocus.current = target >= lastPage ? "previous" : target <= 1 ? "next" : undefined;
    onPage(target);
  };

  return (
    <nav ref={navRef} aria-label={label} className={styles.pager}>
      <p role="status" className={styles.range}>
        {`Showing ${String(first)} to ${String(last)} of ${String(total)}`}
      </p>
      <div className={styles.buttons}>
        <Button
          ref={previousRef}
          variant="secondary"
          disabled={atStart}
          aria-disabled={busy ? true : undefined}
          {...tracking}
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
          {...tracking}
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
