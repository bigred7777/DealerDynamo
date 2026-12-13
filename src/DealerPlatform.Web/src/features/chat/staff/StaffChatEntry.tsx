import { MenuLink } from "../../../app/ConsoleFrame";
import { paths } from "../../../app/paths";
import { chatKeys, useChatCountsLive, useReReadEvery } from "../chatQueries";
import { UnreadCount } from "../parts/UnreadCount";
import { useStaffChatEvery } from "./staffClock";
import { staffWords } from "./staffWords";
import { useStaffInbox } from "./useStaffInbox";

/**
 * The staff menu's "Dealer chat" (in the staff `Shell`, on every staff page): a link to the inbox with the number of dealerships waiting
 * ("3 dealerships waiting" for screen readers; nothing for none, while loading or after a failure, which the inbox page reports). The
 * only chat read on other staff pages; a `support` nudge of any dealership reads it again (`useChatCountsLive`), as does a reconnect, and
 * it is read again every minute while the page is visible (`useReReadEvery`). Not under "view as" (the `Shell` leaves it out there).
 */
export function StaffChatEntry() {
  useChatCountsLive();
  useReReadEvery(chatKeys.staffInbox, useStaffChatEvery());
  const { data } = useStaffInbox();
  const waiting = data?.waiting ?? 0;
  return (
    <MenuLink to={paths.staffChat.inbox} after={waiting > 0 ? <UnreadCount count={waiting} label={staffWords.waitingCount} /> : undefined}>
      {staffWords.menu}
    </MenuLink>
  );
}
