import type { ReactNode } from "react";
import { Outlet, useMatch } from "react-router";
import { reconnectingRegionLabel, useReconnecting } from "../features/chat/parts/reconnecting";
import { ReconnectingAnnouncer, ReconnectingBanner } from "../features/chat/parts/ReconnectingBanner";
import { StaffChatEntry } from "../features/chat/staff/StaffChatEntry";
import { ConsoleFrame, MenuLink } from "./ConsoleFrame";
import { SignOutButton } from "./guardViews";
import { paths, routePatterns } from "./paths";
import styles from "./Shell.module.css";
import { useAuth } from "./useAuth";

/**
 * The staff console's frame (`ConsoleFrame`): the side menu (Dealers; Dealer chat with the number of dealerships waiting), the
 * signed-in operator's email and "Sign out", and the <main> the pages render into (`children`, else the matched child route). Focus on
 * a change of page, the skip link and the first-page rule are the frame's (see `ConsoleFrame`). Used as the layout route of the staff
 * routes, inside `RequireStaff`.
 *
 * Under a "view as" address (`/view-as/...`, whose start, loading and not-found pages use this frame) the menu has no "Dealer chat" and
 * nothing of chat runs. On the dealer chat pages (`/chats/...`) only: while the live connection is lost, one line says so in the banner region "Connection"
 * (mounted only then), and a hidden polite node there at all times says it to screen readers. Other staff pages keep their layout.
 */
const viewAsPrefix = "/view-as";

export function Shell({ children }: { children?: ReactNode }) {
  const { operator } = useAuth();
  const onChat = useMatch({ path: routePatterns.staffChat, end: false }) !== null;
  // Under a "view as" address (its start and loading pages use this frame too) nothing of chat runs: no entry, no count, no read.
  // The prefix alone, so the bare `/view-as` and `/view-as/` (the not-found page in this frame) count too; any case, as the router matches.
  const viewingAs = useMatch({ path: viewAsPrefix, end: false }) !== null;
  const reconnecting = useReconnecting();
  return (
    <ConsoleFrame
      banner={onChat && reconnecting ? { label: reconnectingRegionLabel, content: <ReconnectingBanner /> } : undefined}
      product={
        <>
          DealerDynamo <span className={styles.productArea}>Staff</span>
        </>
      }
      menu={
        <>
          <li>
            <MenuLink to={paths.dealers}>Dealers</MenuLink>
          </li>
          {!viewingAs && (
            <li>
              <StaffChatEntry />
            </li>
          )}
        </>
      }
      account={
        <>
          {operator?.email !== null && operator?.email !== undefined && (
            <p className={styles.signedInAs}>
              Signed in as <span className={styles.email}>{operator.email}</span>
            </p>
          )}
          <SignOutButton />
        </>
      }
    >
      {children ?? <Outlet />}
      {onChat && <ReconnectingAnnouncer />}
    </ConsoleFrame>
  );
}
