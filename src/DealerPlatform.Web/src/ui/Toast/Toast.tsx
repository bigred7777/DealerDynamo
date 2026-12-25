import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import { Link, useLocation } from "react-router";
import { Button } from "../Button/Button";
import { cx } from "../cx";
import type { Tone } from "../palette";
import shared from "../shared.module.css";
import { ToastContext, toastIdAttribute, toastRegionAttribute, type ToastApi, type ToastLink, type ToastOptions } from "./toastContext";
import styles from "./Toast.module.css";

/** How long a toast stays, in milliseconds, while the pointer and focus are elsewhere. */
export const toastDuration = 6000;
/** The most toasts shown at once, so the stack never hides much of the page. Over it, the oldest that does not stay closes; one that stays closes only for another. */
export const maxVisibleToasts = 3;

interface ToastEntry {
  id: number;
  message: string;
  tone: Tone;
  link?: ToastLink | undefined;
  stays: boolean;
  /** There was no place for it (all that show stay): it is announced for `toastDuration`, not shown. */
  spokenOnly?: true;
}

const prefixes: Partial<Record<Tone, string>> = { bad: "Problem: ", warn: "Warning: " };

/** Marks a visible toast that stays until it is closed. */
const toastStaysAttribute = "data-toast-stays";

/** `toasts` with `added`, and without the one that must go for it: the oldest that does not stay (`added` itself if all others stay), else the oldest. */
function withAdded(toasts: ToastEntry[], added: ToastEntry): ToastEntry[] {
  const shown = [...toasts.filter((toast) => toast.spokenOnly !== true), added];
  if (shown.length <= maxVisibleToasts) return [...toasts, added];
  const goes = shown.find((toast) => !toast.stays) ?? shown[0];
  return goes === added ? [...toasts, { ...added, spokenOnly: true }] : [...toasts.filter((toast) => toast !== goes), added];
}

function MessageText({ toast }: { toast: ToastEntry }) {
  const prefix = prefixes[toast.tone];
  return (
    <>
      {prefix !== undefined && <strong>{prefix}</strong>}
      {toast.message}
    </>
  );
}

/** A toast's words in the live region. One that is not shown ends by itself; the others end with their visible toast. */
function SpokenText({ toast, onEnd }: { toast: ToastEntry; onEnd: (id: number, hadFocus: boolean) => void }) {
  const { id, spokenOnly } = toast;
  useEffect(() => {
    if (spokenOnly !== true) return undefined;
    const timer = setTimeout(() => {
      onEnd(id, false);
    }, toastDuration);
    return () => {
      clearTimeout(timer);
    };
  }, [id, spokenOnly, onEnd]);
  return (
    <p>
      <MessageText toast={toast} />
    </p>
  );
}

/**
 * The toast's link (a router link, so it needs the router: the app's ToastProvider sits inside it). Following it closes the toast. When
 * it leads to another page, focus is not put back where it came from: the new page takes it (its heading). When it leads to the page
 * already shown, focus goes back as on Close.
 */
function ToastLinkView({ link, describedBy, onFollow }: { link: ToastLink; describedBy: string; onFollow: (samePage: boolean) => void }) {
  const location = useLocation();
  return (
    <Link
      to={link.to}
      className={styles.link}
      aria-describedby={describedBy}
      onClick={(event) => {
        if (event.button === 0 && !event.metaKey && !event.ctrlKey && !event.shiftKey && !event.altKey) link.onFollow?.();
        onFollow(`${location.pathname}${location.search}` === link.to);
      }}
    >
      {link.label}
    </Link>
  );
}

interface ToastItemProps {
  toast: ToastEntry;
  onDismiss: (id: number, hadFocus: boolean) => void;
  /** Called when focus enters this toast from outside the toast list, with the element it came from. */
  onFocusEnter: (from: HTMLElement | null) => void;
}

function ToastItem({ toast, onDismiss, onFocusEnter }: ToastItemProps) {
  const [paused, setPaused] = useState(false);
  const [hovered, setHovered] = useState(false);
  const itemRef = useRef<HTMLLIElement>(null);
  const messageId = `toast-${String(toast.id)}-message`;

  const dismiss = useCallback(() => {
    onDismiss(toast.id, itemRef.current?.contains(document.activeElement) === true);
  }, [onDismiss, toast.id]);

  useEffect(() => {
    if (toast.stays || paused || hovered) return undefined;
    const timer = setTimeout(dismiss, toastDuration);
    return () => {
      clearTimeout(timer);
    };
  }, [toast.stays, paused, hovered, dismiss]);

  function handleKeyDown(event: KeyboardEvent<HTMLLIElement>) {
    if (event.key === "Escape") {
      event.stopPropagation();
      dismiss();
    }
  }

  return (
    // Pausing on hover and focus gives people time to read or reach the Close button (WCAG 2.2.1). Escape is handled on the item
    // so it works wherever focus is inside it; the Close button is the keyboard control.
    // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions
    <li
      ref={itemRef}
      className={cx(styles.toast, styles[toast.tone], toast.link !== undefined && styles.withLink)}
      data-tone={toast.tone}
      {...{ [toastIdAttribute]: String(toast.id), ...(toast.stays ? { [toastStaysAttribute]: "" } : {}) }}
      onMouseEnter={() => {
        setHovered(true);
      }}
      onMouseLeave={() => {
        setHovered(false);
      }}
      onFocus={(event) => {
        setPaused(true);
        const from = event.relatedTarget;
        if (!(from instanceof Element && from.closest(`[${toastRegionAttribute}]`) !== null)) {
          onFocusEnter(from instanceof HTMLElement ? from : null);
        }
      }}
      onBlur={(event) => {
        if (!event.currentTarget.contains(event.relatedTarget)) setPaused(false);
      }}
      onKeyDown={handleKeyDown}
    >
      <p id={messageId} className={styles.message}>
        <MessageText toast={toast} />
      </p>
      {toast.link !== undefined && (
        <ToastLinkView
          link={toast.link}
          describedBy={messageId}
          onFollow={(samePage) => {
            // To another page: closed without putting focus back (the new page's heading takes it). To this page: as Close.
            if (samePage) dismiss();
            else onDismiss(toast.id, false);
          }}
        />
      )}
      <Button variant="link" aria-describedby={messageId} className={styles.close} onClick={dismiss}>
        Close
      </Button>
    </li>
  );
}

/**
 * Where focus goes when a focused toast closes and the element focus came from is gone: <main>. The staff console's <main> is
 * focusable already (tabindex -1, no outline of its own); elsewhere it is made focusable here.
 */
function focusFallback() {
  const main = document.querySelector("main");
  if (main === null) return;
  if (!main.hasAttribute("tabindex")) main.setAttribute("tabindex", "-1");
  main.focus();
}

/**
 * Provides useToast(). Announcements and the visible toasts are kept apart:
 * - a visually hidden role=status live region (polite, not atomic, present from the start) receives only each message's text, so a
 *   new toast is announced once and earlier ones are not re-read;
 * - the visible list, with each toast's Close button, sits in a separate region labelled "Notifications" that is not live and is
 *   rendered only while there are toasts.
 * Each toast dismisses itself after `toastDuration`, paused while hovered or focused (one that `stays` does not); Close or Escape
 * closes it. When a focused
 * toast closes, focus returns to the element it came from (or <main>).
 */
export function ToastProvider({ children }: { children: ReactNode }) {
  const [toasts, setToasts] = useState<ToastEntry[]>([]);
  const nextId = useRef(1);
  const returnFocusRef = useRef<HTMLElement | null>(null);

  const dismiss = useCallback((id: number, hadFocus: boolean) => {
    if (hadFocus) {
      // Move focus before the toast is removed, so it never drops to <body>.
      const target = returnFocusRef.current;
      if (target?.isConnected === true) target.focus();
      else focusFallback();
    }
    setToasts((current) => current.filter((toast) => toast.id !== id));
  }, []);

  const api = useMemo<ToastApi>(
    () => ({
      show(message: string, options?: ToastOptions) {
        const id = nextId.current++;
        const stays = options?.stays ?? false;
        // At the cap, the one that must go closes first (`withAdded`'s rule; focus inside it goes back as on Close).
        const shown = [...document.querySelectorAll(`[${toastIdAttribute}]`)];
        const oldest = shown.length >= maxVisibleToasts ? (shown.find((item) => !item.hasAttribute(toastStaysAttribute)) ?? (stays ? shown[0] : undefined)) : undefined;
        if (oldest !== undefined) dismiss(Number(oldest.getAttribute(toastIdAttribute)), oldest.contains(document.activeElement));
        setToasts((current) => withAdded(current, { id, message, tone: options?.tone ?? "neutral", link: options?.link, stays }));
        return id;
      },
      dismiss(id: number) {
        const item = document.querySelector(`[${toastIdAttribute}="${String(id)}"]`);
        dismiss(id, item?.contains(document.activeElement) === true);
      },
      dismissAll() {
        setToasts([]);
      },
    }),
    [dismiss],
  );

  const rememberReturnFocus = useCallback((from: HTMLElement | null) => {
    returnFocusRef.current = from;
  }, []);

  // While toasts show, the page keeps room at its bottom (a class on <html>, see Toast.module.css), so its last rows can be scrolled
  // clear of them and a focused element scrolls above them.
  const visible = toasts.filter((toast) => toast.spokenOnly !== true);
  const showing = visible.length > 0;
  useEffect(() => {
    const room = styles.roomForToasts;
    if (!showing || room === undefined) return undefined;
    const root = document.documentElement;
    root.classList.add(room);
    return () => {
      root.classList.remove(room);
    };
  }, [showing]);

  const regionProps = { [toastRegionAttribute]: "" };

  return (
    <ToastContext value={api}>
      {children}
      <div role="status" aria-live="polite" aria-atomic="false" className={shared.visuallyHidden}>
        {toasts.map((toast) => (
          <SpokenText key={toast.id} toast={toast} onEnd={dismiss} />
        ))}
      </div>
      {/* Only while there are toasts: an empty landmark would be listed by screen readers for nothing. */}
      {showing && (
        <section aria-label="Notifications" className={styles.region} {...regionProps}>
          <ul className={styles.list}>
            {visible.map((toast) => (
              <ToastItem key={toast.id} toast={toast} onDismiss={dismiss} onFocusEnter={rememberReturnFocus} />
            ))}
          </ul>
        </section>
      )}
    </ToastContext>
  );
}
