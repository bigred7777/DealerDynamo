import shared from "../../../ui/shared.module.css";
import { chatWords } from "../chatWords";
import styles from "./UnreadCount.module.css";

export interface UnreadCountProps {
  count: number;
  /** The words screen readers hear for `count` (default "{n} unread"), such as "3 dealerships waiting" on the staff menu. */
  label?: (count: number) => string;
}

/** A count: nothing for none; "99+" at most on screen, the exact number in words ("142 unread") for screen readers. */
export function UnreadCount({ count, label = chatWords.unread }: UnreadCountProps) {
  if (count <= 0) return null;
  return (
    <span className={styles.count}>
      <span aria-hidden="true">{count > 99 ? "99+" : String(count)}</span>
      <span className={shared.visuallyHidden}>{label(count)}</span>
    </span>
  );
}
