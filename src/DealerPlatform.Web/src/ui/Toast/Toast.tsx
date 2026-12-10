import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import { Button } from "../Button/Button";
import { cx } from "../cx";
import type { Tone } from "../palette";
import { ToastContext, type ToastApi, type ToastOptions } from "./toastContext";
import styles from "./Toast.module.css";

/** How long a toast stays, in milliseconds, while the pointer and focus are elsewhere. */
export const toastDuration = 6000;

interface ToastEntry {
  id: number;
  message: string;
  tone: Tone;
}

const prefixes: Partial<Record<Tone, string>> = { bad: "Problem: ", warn: "Warning: " };

function ToastItem({ toast, onDismiss }: { toast: ToastEntry; onDismiss: (id: number) => void }) {
  const [paused, setPaused] = useState(false);
  const [hovered, setHovered] = useState(false);
  const messageId = `toast-${String(toast.id)}-message`;

  useEffect(() => {
    if (paused || hovered) return undefined;
    const timer = setTimeout(() => {
      onDismiss(toast.id);
    }, toastDuration);
    return () => {
      clearTimeout(timer);
    };
  }, [paused, hovered, onDismiss, toast.id]);

  function handleKeyDown(event: KeyboardEvent<HTMLLIElement>) {
    if (event.key === "Escape") {
      event.stopPropagation();
      onDismiss(toast.id);
    }
  }

  const prefix = prefixes[toast.tone];
  return (
    // Pausing on hover and focus gives people time to read or reach the Close button (WCAG 2.2.1). Escape is handled on the item
    // so it works wherever focus is inside it; the Close button is the keyboard control.
    // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions
    <li
      className={cx(styles.toast, styles[toast.tone])}
      onMouseEnter={() => {
        setHovered(true);
      }}
      onMouseLeave={() => {
        setHovered(false);
      }}
      onFocus={() => {
        setPaused(true);
      }}
      onBlur={(event) => {
        if (!event.currentTarget.contains(event.relatedTarget)) setPaused(false);
      }}
      onKeyDown={handleKeyDown}
    >
      <p id={messageId} className={styles.message}>
        {prefix !== undefined && <strong>{prefix}</strong>}
        {toast.message}
      </p>
      <Button
        variant="link"
        aria-describedby={messageId}
        className={styles.close}
        onClick={() => {
          onDismiss(toast.id);
        }}
      >
        Close
      </Button>
    </li>
  );
}

/**
 * Provides useToast(). Toasts are listed in one polite live region (role=status, present from the start, so each new toast is
 * announced) at the bottom of the screen. Each dismisses itself after `toastDuration`, paused while hovered or focused, and has
 * a Close button; Escape inside a toast closes it.
 */
export function ToastProvider({ children }: { children: ReactNode }) {
  const [toasts, setToasts] = useState<ToastEntry[]>([]);
  const nextId = useRef(1);

  const dismiss = useCallback((id: number) => {
    setToasts((current) => current.filter((toast) => toast.id !== id));
  }, []);

  const api = useMemo<ToastApi>(
    () => ({
      show(message: string, options?: ToastOptions) {
        const id = nextId.current++;
        setToasts((current) => [...current, { id, message, tone: options?.tone ?? "neutral" }]);
      },
    }),
    [],
  );

  return (
    <ToastContext value={api}>
      {children}
      <section role="status" aria-live="polite" aria-label="Notifications" className={styles.region}>
        {toasts.length > 0 && (
          <ul className={styles.list}>
            {toasts.map((toast) => (
              <ToastItem key={toast.id} toast={toast} onDismiss={dismiss} />
            ))}
          </ul>
        )}
      </section>
    </ToastContext>
  );
}
