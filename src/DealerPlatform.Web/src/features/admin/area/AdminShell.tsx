import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState, type ReactNode } from "react";
import { Link, matchPath, Outlet, useLocation } from "react-router";
import { adminAccessLostText, adminAccessLostTitle } from "../../../app/adminAccessNotice";
import { ConsoleFrame, MenuLink } from "../../../app/ConsoleFrame";
import { SignOutButton } from "../../../app/guardViews";
import { adminPages, paths } from "../../../app/paths";
import shellStyles from "../../../app/Shell.module.css";
import { useAuth } from "../../../app/useAuth";
import { usePageTitle } from "../../../app/usePageTitle";
import { useViewerToday } from "../../../app/useViewerToday";
import { Button, PageHeader } from "../../../ui";
import { useAdminArea } from "./AdminAreaContext";
import { adminPrefix } from "./adminKeys";
import type { AdminPageContext } from "./adminPage";
import styles from "./AdminShell.module.css";
import { useAdminOverview } from "./useAdminOverview";
import { useAdminAreaPaths } from "./useAdminAreaPaths";
import { useAreaAccess } from "./useAreaAccess";

export interface AdminShellProps {
  /**
   * Shown full width above the menu and the page, after the skip link, in a region named "Viewing as the dealer": the view-as banner
   * (Task 10). Leave it out in dealer mode: nothing is rendered for it.
   */
  banner?: ReactNode;
  /**
   * The menu's last entry, the way into the dealership's chat ("Chat" with its unread count), given by the route table in dealer mode.
   * Leave it out for none (view-as mode: staff never see chat). The area itself knows nothing of chat and asks it for nothing.
   */
  chatEntry?: ReactNode;
  /**
   * The way into the CRM area, before the chat entry, given by the route table in dealer mode: a whole list item ("CRM") or nothing
   * (an administrator with no CRM permission), so it is rendered as given, not wrapped. Leave it out for none (view-as mode: staff
   * never see the CRM). The area itself knows nothing of the CRM.
   */
  crmEntry?: ReactNode;
  /** Tests: a fixed "today" for the pages (`useAdminPage().today`). Left out, the viewer's real today, kept current past midnight. */
  today?: Date | undefined;
}

/** The page's h1 and document title, from the page table. Pages render neither. */
function AreaPageHeader({ label }: { label: string }) {
  usePageTitle(label);
  return <PageHeader title={label} />;
}

const notOpenedTitle = "We could not open the administration area";

/**
 * The area's reads were refused as if the person were no longer an administrator: said in place of the page, with a way home. Its
 * heading takes focus, because the page the person was on has gone from under them.
 *
 * `stillAdmin`: the re-check of who they are came back still an administrator (the server's permission cache can lag behind for a
 * minute), so home would lead straight back here. Then it says so and offers "Try again" instead. Each variant is mounted on its
 * own (keyed by the caller), so its heading takes focus and is read when the words change.
 */
function AccessLost({ stillAdmin, onRetry }: { stillAdmin: boolean; onRetry: () => void }) {
  const title = stillAdmin ? notOpenedTitle : adminAccessLostTitle;
  usePageTitle(title);
  const ref = useRef<HTMLDivElement>(null);
  useEffect(() => {
    ref.current?.querySelector<HTMLElement>("h1")?.focus();
  }, []);
  return (
    <div ref={ref} className={styles.accessLost}>
      <PageHeader title={title} />
      {stillAdmin ? (
        <>
          <p className={styles.text}>Try again in a minute.</p>
          <div>
            <Button variant="primary" onClick={onRetry}>
              Try again
            </Button>
          </div>
        </>
      ) : (
        <>
          <p className={styles.text}>{adminAccessLostText}</p>
          <p className={styles.text}>
            <Link to={paths.home}>Go to your start page</Link>
          </p>
        </>
      )}
    </div>
  );
}

/**
 * The dealer administration area's frame (`ConsoleFrame`, shared with the staff console): the dark side menu with the dealer's name
 * and "Admin", the area's pages (Overview, then the seven other pages of `adminPages`) and, in dealer mode, the chat entry (`chatEntry`);
 * in dealer mode the signed-in person and "Sign out" (in view-as mode neither: the banner says who is looking); and the page.
 *
 * - Links go to `paths.admin` in dealer mode and `paths.viewAs(tenantId)` in view-as mode.
 * - It owns each page's h1 and document title (the page's name from the table); pages render neither and never move focus. The frame
 *   moves focus to the new h1 on every change of page (not on a fresh load). An address in the area that is no page gets the child
 *   route's own not-found page.
 * - The dealer's name comes from the overview (`useAdminOverview`); until it arrives, or if it fails, the line reads "Your
 *   dealership" (the overview page shows the failure and "Try again").
 * - In dealer mode, a read of the admin endpoints refused because the person is no longer an administrator replaces the menu and the
 *   page with a plain explanation and re-checks who they are (`auth.refresh()`, once); the guard then takes them to their start page,
 *   where it is said again. If the re-check still says administrator, it says the area could not be opened and offers "Try again",
 *   which resets the area's queries and starts the shell afresh. A read refused because the account may no longer use DealerDynamo
 *   re-checks too, which leads to the access-denied page.
 */
export function AdminShell(props: AdminShellProps) {
  const area = useAdminArea();
  const queryClient = useQueryClient();
  const [attempt, setAttempt] = useState(0);
  const retry = () => {
    // The refused reads are reset (their errors gone, active ones read again), then the shell starts afresh: its kept access state
    // and its "re-checked" flag go with the old instance.
    void queryClient.resetQueries({ queryKey: adminPrefix(area) });
    setAttempt((count) => count + 1);
  };
  return <AdminShellAttempt key={attempt} {...props} onRetry={retry} />;
}

function AdminShellAttempt({ banner, chatEntry, crmEntry, today: fixedToday, onRetry }: AdminShellProps & { onRetry: () => void }) {
  const area = useAdminArea();
  const auth = useAuth();
  const { pathname } = useLocation();
  const overview = useAdminOverview();
  const access = useAreaAccess();
  const today = useViewerToday(fixedToday);
  const areaPaths = useAdminAreaPaths();
  const rechecked = useRef(false);
  const [recheckDone, setRecheckDone] = useState(false);

  // Whether this shell is still mounted when the re-check answers (not tied to the effect below, which re-runs as `auth` changes).
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);

  useEffect(() => {
    if (access === "ok" || rechecked.current) return;
    rechecked.current = true;
    // If the person is no longer an administrator, the guard leaves the area before this matters.
    void auth.refresh().then(() => {
      if (mounted.current) setRecheckDone(true);
    });
  }, [access, auth]);

  const current = adminPages.find((entry) => matchPath({ path: areaPaths[entry.page], end: true }, pathname) !== null);
  const accessLost = access === "adminRemoved";
  // Read at render time: once the re-check is done and this shell is still here, the role check still says administrator.
  const stillAdmin = recheckDone && auth.user?.isTenantAdmin === true;
  const name = overview.data?.name ?? "Your dealership";
  const user = area.mode === "dealer" ? auth.user : undefined;
  const context: AdminPageContext = { today };

  return (
    <ConsoleFrame
      banner={banner === undefined ? undefined : { label: "Viewing as the dealer", content: banner }}
      product={
        <>
          {name} <span className={shellStyles.productArea}>Admin</span>
        </>
      }
      menu={
        accessLost ? null : (
          <>
            {adminPages.map((entry) => (
              <li key={entry.page}>
                <MenuLink to={areaPaths[entry.page]} end={entry.page === "overview"}>
                  {entry.label}
                </MenuLink>
              </li>
            ))}
            {crmEntry}
            {chatEntry !== undefined && chatEntry !== null && <li>{chatEntry}</li>}
          </>
        )
      }
      account={
        area.mode === "dealer" ? (
          <>
            {user !== undefined && (
              <p className={shellStyles.signedInAs}>
                Signed in as <span className={shellStyles.email}>{user.email}</span>
              </p>
            )}
            <SignOutButton />
          </>
        ) : null
      }
    >
      {accessLost ? (
        <AccessLost key={stillAdmin ? "still" : "lost"} stillAdmin={stillAdmin} onRetry={onRetry} />
      ) : (
        <>
          {current !== undefined && <AreaPageHeader label={current.label} />}
          <Outlet context={context} />
        </>
      )}
    </ConsoleFrame>
  );
}
