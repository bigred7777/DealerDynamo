import { Link } from "react-router";
import { EmptyState } from "../../../ui";
import { colleagueLastMessage, orderColleagues, type ChatColleague } from "../chatModel";
import { chatWords } from "../chatWords";
import styles from "./ColleagueList.module.css";
import { StatusDot } from "./StatusDot";
import { UnreadCount } from "./UnreadCount";

export interface ColleagueListProps {
  colleagues: readonly ChatColleague[];
  /** Where a colleague's conversation opens. Given the whole colleague: one who is no longer active is opened by `threadId`. */
  hrefFor: (colleague: ChatColleague) => string;
  now: () => Date;
  /** The empty state's heading level, to fit the page. Default 2. */
  headingLevel?: 2 | 3;
}

/**
 * The dealership's other users, each a link to the conversation with them: name, status (or "No longer active"), unread count and the
 * time of the last message. Active before inactive, then unread first, then Online, Away, Offline, then by name.
 */
export function ColleagueList({ colleagues, hrefFor, now, headingLevel = 2 }: ColleagueListProps) {
  if (colleagues.length === 0) {
    return (
      <EmptyState title={chatWords.colleaguesEmpty} headingLevel={headingLevel}>
        <p>{chatWords.colleaguesEmptyDetail}</p>
      </EmptyState>
    );
  }
  return (
    <ul className={styles.list} aria-label={chatWords.colleagues}>
      {orderColleagues(colleagues).map((colleague) => {
        const last = colleagueLastMessage(colleague.lastMessageAt, now);
        return (
          <li key={colleague.userId}>
            <Link to={hrefFor(colleague)} className={styles.row}>
              <span className={styles.name}>{colleague.displayName}</span>
              {colleague.active ? <StatusDot status={colleague.status} /> : <span className={styles.inactive}>{chatWords.noLongerActive}</span>}
              <UnreadCount count={colleague.unread} />
              <span className={styles.last}>{last === undefined ? chatWords.noMessagesYet : chatWords.lastMessage(last)}</span>
            </Link>
          </li>
        );
      })}
    </ul>
  );
}
