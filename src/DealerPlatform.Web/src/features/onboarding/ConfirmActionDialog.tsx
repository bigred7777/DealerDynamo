import type { ReactNode } from "react";
import { Button, Dialog } from "../../ui";
import styles from "./Onboarding.module.css";

export interface ConfirmActionDialogProps {
  /** The question, naming the action ("Buy a phone number for Example North Store?"). */
  title: string;
  /** What will happen, in plain words: what it does, what it costs, what cannot be undone. */
  children: ReactNode;
  /** The confirming button's words ("Buy the number"). */
  confirmLabel: string;
  /** `danger` for an action that cannot be undone or costs money. Default `primary`. */
  tone?: "primary" | "danger" | undefined;
  /** The action is running: the dialog cannot be closed and the button shows it is working. */
  busy?: boolean | undefined;
  /** A problem to show inside the dialog (it stays open). */
  problem?: ReactNode;
  onConfirm: () => void;
  onClose: () => void;
}

/**
 * The confirmation before an action that registers something with carriers, buys something, sends a real message or switches
 * something on. Cancel closes it; the confirming button starts the action (the caller keeps it single-flight and closes the dialog
 * once the action has settled, showing the outcome in the step's panel). While it runs, the dialog says it can take a minute or two.
 */
export function ConfirmActionDialog({ title, children, confirmLabel, tone = "primary", busy = false, problem, onConfirm, onClose }: ConfirmActionDialogProps) {
  return (
    <Dialog
      title={title}
      onClose={onClose}
      busy={busy}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} disabled={busy}>
            Cancel
          </Button>
          <Button variant={tone} busy={busy} onClick={onConfirm}>
            {confirmLabel}
          </Button>
        </>
      }
    >
      <div className={styles.dialogText}>
        {children}
        {busy && (
          <p className={styles.line} role="status">
            This can take a minute or two. Keep this page open.
          </p>
        )}
        {problem}
      </div>
    </Dialog>
  );
}
