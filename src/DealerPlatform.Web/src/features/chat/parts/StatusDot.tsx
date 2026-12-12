import shared from "../../../ui/shared.module.css";
import type { ChatStatus } from "../chatModel";
import { chatWords } from "../chatWords";
import styles from "./StatusDot.module.css";

export interface StatusDotProps {
  status: ChatStatus;
  /** Keep the word for screen readers only, where the status is written beside it already. Default false: the word shows. */
  hideWord?: boolean;
}

/** A colleague's status: a dot that differs in shape as well as colour (filled, half, ring), and always the word. */
export function StatusDot({ status, hideWord = false }: StatusDotProps) {
  return (
    <span className={styles.status}>
      <span className={styles[`dot${status}`]} aria-hidden="true" data-status={status} />
      <span className={hideWord ? shared.visuallyHidden : styles.word}>{chatWords.status[status]}</span>
    </span>
  );
}
