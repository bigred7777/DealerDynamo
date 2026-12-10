import { Dialog as RadixDialog } from "radix-ui";
import { useLayoutEffect, useRef, type ReactNode } from "react";
import { Button } from "../Button/Button";
import styles from "./Dialog.module.css";

export interface DialogProps {
  /** Default true, so callers can render it conditionally ({open && <Dialog …/>}) or control it with this prop. */
  open?: boolean | undefined;
  /** Names the dialog; shown as its heading. */
  title: string;
  /** Describes the dialog (aria-describedby); shown under the title. */
  description?: string | undefined;
  /** Called on Escape, a click outside, or the Close button, unless busy. The caller closes the dialog. */
  onClose: () => void;
  children?: ReactNode;
  /** The dialog's buttons, for example Cancel and the confirming action. Pass null for none. */
  footer: ReactNode;
  /** Work is under way: Escape and outside clicks do nothing and the Close button is disabled. */
  busy?: boolean | undefined;
}

/**
 * A modal dialog on Radix Dialog. Focus moves to the dialog when it opens, is trapped inside while open, and returns to the element
 * that had focus before (normally the button that opened it) when it closes. Radix's Overlay is not used: it locks scrolling by
 * injecting a style element, which the Content-Security-Policy blocks. The backdrop here is a plain element styled by CSS.
 */
export function Dialog({ open = true, title, description, onClose, children, footer, busy = false }: DialogProps) {
  const contentRef = useRef<HTMLDivElement>(null);
  const returnFocusRef = useRef<HTMLElement | null>(null);

  // Runs before Radix moves focus into the dialog (its content mounts in a later commit), so this is the opener.
  useLayoutEffect(() => {
    if (open) {
      returnFocusRef.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    }
  }, [open]);

  const descriptionProps = description === undefined ? { "aria-describedby": undefined } : {};

  return (
    <RadixDialog.Root
      open={open}
      onOpenChange={(next) => {
        if (!next && !busy) onClose();
      }}
    >
      <RadixDialog.Portal>
        <div className={styles.backdrop} data-testid="dialog-backdrop">
          <RadixDialog.Content
            ref={contentRef}
            className={styles.dialog}
            {...descriptionProps}
            onOpenAutoFocus={(event) => {
              event.preventDefault();
              contentRef.current?.focus();
            }}
            onCloseAutoFocus={(event) => {
              event.preventDefault();
              const target = returnFocusRef.current;
              if (target?.isConnected === true) target.focus();
            }}
            onEscapeKeyDown={(event) => {
              if (busy) event.preventDefault();
            }}
            onInteractOutside={(event) => {
              if (busy) event.preventDefault();
            }}
          >
            <div className={styles.header}>
              <RadixDialog.Title className={styles.title}>{title}</RadixDialog.Title>
              <RadixDialog.Close asChild>
                <Button variant="secondary" disabled={busy} className={styles.close}>
                  Close
                </Button>
              </RadixDialog.Close>
            </div>
            {description !== undefined && (
              <RadixDialog.Description className={styles.description}>{description}</RadixDialog.Description>
            )}
            {children !== undefined && children !== null && <div className={styles.body}>{children}</div>}
            {footer !== undefined && footer !== null && <div className={styles.footer}>{footer}</div>}
          </RadixDialog.Content>
        </div>
      </RadixDialog.Portal>
    </RadixDialog.Root>
  );
}
