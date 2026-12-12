import shared from "../../../ui/shared.module.css";
import { chatWords } from "../chatWords";
import styles from "./UnreadCount.module.css";

/** How many unread messages: nothing for none; "99+" at most on screen, the exact number ("142 unread") for screen readers. */
export function UnreadCount({ count }: { count: number }) {
  if (count <= 0) return null;
  return (
    <span className={styles.count}>
      <span aria-hidden="true">{count > 99 ? "99+" : String(count)}</span>
      <span className={shared.visuallyHidden}>{chatWords.unread(count)}</span>
    </span>
  );
}
