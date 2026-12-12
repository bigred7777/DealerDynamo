import { MenuLink } from "../../../app/ConsoleFrame";
import { paths } from "../../../app/paths";
import { useChatSummary } from "../chatQueries";
import { UnreadCount } from "../parts/UnreadCount";
import { dealerWords } from "./dealerWords";

/**
 * The administration menu's way into chat (filled into `AdminShell`'s `chatEntry` slot by the route table, dealer mode only): "Chat"
 * with every unread message, colleagues' and support's together.
 */
export function AdminChatEntry() {
  const { data } = useChatSummary();
  const total = (data?.colleaguesUnread ?? 0) + (data?.supportUnread ?? 0);
  return (
    <MenuLink to={paths.chat.home} after={total > 0 ? <UnreadCount count={total} /> : undefined}>
      {dealerWords.adminChat}
    </MenuLink>
  );
}
