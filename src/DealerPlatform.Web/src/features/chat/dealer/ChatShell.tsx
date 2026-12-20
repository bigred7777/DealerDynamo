import { useEffect, useMemo, useRef, useState } from "react";
import { Outlet, useLocation, useNavigate } from "react-router";
import { adminAccessLostText, adminAccessLostTitle, readAdminAccessLost } from "../../../app/adminAccessNotice";
import { ConsoleFrame, MenuLink } from "../../../app/ConsoleFrame";
import { crmAccessOf } from "../../../app/crmAccess";
import { SignOutButton } from "../../../app/guardViews";
import { paths } from "../../../app/paths";
import shellStyles from "../../../app/Shell.module.css";
import { useAuth } from "../../../app/useAuth";
import { Banner } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { useChatSummary, useColleagues } from "../chatQueries";
import { chatWords } from "../chatWords";
import { reconnectingRegionLabel, useReconnecting } from "../parts/reconnecting";
import { ReconnectingAnnouncer, ReconnectingBanner } from "../parts/ReconnectingBanner";
import { UnreadCount } from "../parts/UnreadCount";
import { ChatShellContext, type ChatShellContextValue, type OpenConversation } from "./chatShellContext";
import { useChatTiming } from "./chatTiming";
import { dealerWords } from "./dealerWords";
import { useChatAccess } from "./useChatAccess";

const noticeId = "admin-access-lost";
/** Arrival lines kept in the announcer (each new line is a new node, so a repeat is announced again). */
const keptLines = 5;

/**
 * Announces, politely, a new message in a conversation that is not on screen: "New message from {name}" when a colleague's unread count
 * rises (the name from the colleague list; the nudge carries ids only), "New message in DealerDynamo support" when support's does. The
 * first read and a fall say nothing; never the text; focus never moves. The conversation on screen announces its own.
 */
function useArrivals(
  colleagues: readonly { userId: string; displayName: string; threadId: string | null; unread: number }[] | undefined,
  supportUnread: number | null | undefined,
  open: OpenConversation,
) {
  const [lines, setLines] = useState<{ id: number; text: string }[]>([]);
  const seen = useRef<{ colleagues?: Map<string, number>; support?: number | null }>({});
  const openRef = useRef(open);
  const nextId = useRef(0);
  useEffect(() => {
    openRef.current = open;
  }, [open]);

  const say = (texts: string[]) => {
    if (texts.length === 0) return;
    setLines((current) => [
      ...current,
      ...texts.map((text) => {
        nextId.current += 1;
        return { id: nextId.current, text };
      }),
    ].slice(-keptLines));
  };

  useEffect(() => {
    if (colleagues === undefined) return;
    const before = seen.current.colleagues;
    seen.current.colleagues = new Map(colleagues.map((c) => [c.userId.toLowerCase(), c.unread]));
    if (before === undefined) return;
    say(
      colleagues
        .filter((c) => c.threadId?.toLowerCase() !== openRef.current && c.unread > (before.get(c.userId.toLowerCase()) ?? 0))
        .map((c) => chatWords.newMessageFrom(c.displayName)),
    );
  }, [colleagues]);

  useEffect(() => {
    if (supportUnread === undefined) return;
    const before = seen.current.support;
    seen.current.support = supportUnread;
    if (before === undefined || supportUnread === null || openRef.current === "support") return;
    if (supportUnread > (before ?? 0)) say([dealerWords.newInSupport]);
  }, [supportUnread]);

  return lines;
}

/**
 * The dealership's chat area (`/chat`, chat plan Task 8; design 5.1), on the app's `ConsoleFrame`: the dealership's name and "Chat";
 * the menu (Colleagues, DealerDynamo support only with `chat.support` as the unread summary says, CRM for a person with CRM access,
 * Administration for administrators),
 * each with its unread count; the signed-in person and "Sign out"; and the page.
 *
 * - Counts leave out the conversation on screen (its messages are being read; counting them would show a blip until the read marker
 *   lands): Colleagues is the colleague list's counts without it, support's is hidden on the support page. No count in the title.
 * - The colleague list is read here for the whole area, again every 60 seconds and on a status nudge (`useChatCountsLive`, mounted by
 *   the layout), so pages read it with no timer of their own.
 * - While the live connection is lost, one line says so in the banner region "Connection" (`ReconnectingBanner`, mounted only then),
 *   and a hidden polite node that is always there says it to screen readers (`ReconnectingAnnouncer`).
 * - A read refused because the account may no longer use DealerDynamo leads to the access-denied page (`useChatAccess`).
 * - An administrator sent here because their right was removed meanwhile is told so once, above the page, whose h1 it describes.
 */
export function ChatShell() {
  const { user } = useAuth();
  const { every } = useChatTiming();
  const summary = useChatSummary();
  const colleagues = useColleagues({ every });
  const reconnecting = useReconnecting();
  const [open, setOpen] = useState<OpenConversation>(undefined);
  useChatAccess();

  const location = useLocation();
  const navigate = useNavigate();
  // Read once on arrival, then cleared from the history entry, so a reload or Back does not say it again. Shown on that page only.
  const [noticeFor] = useState(() => (readAdminAccessLost(location.state) ? location.pathname : undefined));
  const statePresent = readAdminAccessLost(location.state);
  useEffect(() => {
    if (statePresent) {
      void navigate({ pathname: location.pathname, search: location.search, hash: location.hash }, { replace: true, state: null });
    }
  }, [statePresent, location.pathname, location.search, location.hash, navigate]);
  const showNotice = noticeFor !== undefined && location.pathname === noticeFor;

  const supportUnread = summary.data?.supportUnread;
  const supportAllowed = supportUnread !== undefined && supportUnread !== null;
  const colleaguesUnread =
    colleagues.data === undefined
      ? open === undefined
        ? (summary.data?.colleaguesUnread ?? 0)
        : 0
      : colleagues.data.filter((c) => c.threadId?.toLowerCase() !== open).reduce((sum, c) => sum + c.unread, 0);
  const lines = useArrivals(colleagues.data, supportUnread, open);

  const context = useMemo<ChatShellContextValue>(() => ({ noticeId: showNotice ? noticeId : undefined, setOpen }), [showNotice]);
  const name = user?.tenantName !== undefined && user.tenantName !== "" ? user.tenantName : dealerWords.yourDealership;

  return (
    <ConsoleFrame
      banner={reconnecting ? { label: reconnectingRegionLabel, content: <ReconnectingBanner /> } : undefined}
      product={
        <>
          {name} <span className={shellStyles.productArea}>{dealerWords.area}</span>
        </>
      }
      menu={
        <>
          <li>
            <MenuLink to={paths.chat.home} end after={colleaguesUnread > 0 ? <UnreadCount count={colleaguesUnread} /> : undefined}>
              {dealerWords.colleagues}
            </MenuLink>
          </li>
          {supportAllowed && (
            <li>
              <MenuLink to={paths.chat.support} after={open !== "support" && supportUnread > 0 ? <UnreadCount count={supportUnread} /> : undefined}>
                {dealerWords.support}
              </MenuLink>
            </li>
          )}
          {user !== undefined && crmAccessOf(user) !== "none" && (
            <li>
              <MenuLink to={paths.crm.home}>{dealerWords.crm}</MenuLink>
            </li>
          )}
          {user?.isTenantAdmin === true && (
            <li>
              <MenuLink to={paths.admin.overview}>{dealerWords.administration}</MenuLink>
            </li>
          )}
        </>
      }
      account={
        <>
          {user !== undefined && (
            <p className={shellStyles.signedInAs}>
              {dealerWords.signedInAs} <span className={shellStyles.email}>{user.email}</span>
            </p>
          )}
          <SignOutButton />
        </>
      }
    >
      <ChatShellContext value={context}>
        {showNotice && (
          <div id={noticeId}>
            {/* Read with the heading (its description), which takes focus on arrival: not a live region as well. */}
            <Banner tone="info" title={adminAccessLostTitle} live={false}>
              {adminAccessLostText}
            </Banner>
          </div>
        )}
        <Outlet />
        <ReconnectingAnnouncer />
        <div aria-live="polite" className={shared.visuallyHidden} data-testid="chat-area-arrivals">
          {lines.map((line) => (
            <p key={line.id}>{line.text}</p>
          ))}
        </div>
      </ChatShellContext>
    </ConsoleFrame>
  );
}
