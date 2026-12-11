import { useEffect, useRef, type ReactNode } from "react";
import { Link, matchPath, Outlet, useLocation } from "react-router";
import { adminAccessLostText, adminAccessLostTitle } from "../../../app/adminAccessNotice";
import { ComingMenuItem, ConsoleFrame, MenuLink } from "../../../app/ConsoleFrame";
import { SignOutButton } from "../../../app/guardViews";
import { adminPages, paths } from "../../../app/paths";
import shellStyles from "../../../app/Shell.module.css";
import { useAuth } from "../../../app/useAuth";
import { usePageTitle } from "../../../app/usePageTitle";
import { useViewerToday } from "../../../app/useViewerToday";
import { PageHeader } from "../../../ui";
import { useAdminArea } from "./AdminAreaContext";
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
  /** Tests: a fixed "today" for the pages (`useAdminPage().today`). Left out, the viewer's real today, kept current past midnight. */
  today?: Date | undefined;
}

/** The page's h1 and document title, from the page table. Pages render neither. */
function AreaPageHeader({ label }: { label: string }) {
  usePageTitle(label);
  return <PageHeader title={label} />;
}

/**
 * The administrator right was removed while the person was in the area: said in place of the page, with a way home. Its heading takes
 * focus, because the page the person was on has gone from under them.
 */
function AccessLost() {
  usePageTitle(adminAccessLostTitle);
  const ref = useRef<HTMLDivElement>(null);
  useEffect(() => {
    ref.current?.querySelector<HTMLElement>("h1")?.focus();
  }, []);
  return (
    <div ref={ref} className={styles.accessLost}>
      <PageHeader title={adminAccessLostTitle} />
      <p className={styles.text}>{adminAccessLostText}</p>
      <p className={styles.text}>
        <Link to={paths.home}>Go to your start page</Link>
      </p>
    </div>
  );
}

/**
 * The dealer administration area's frame (`ConsoleFrame`, shared with the staff console): the dark side menu with the dealer's name
 * and "Admin", the area's pages (Overview, then the six pages of `adminPages`) and the disabled "Chat with DealerDynamo (coming)";
 * in dealer mode the signed-in person and "Sign out" (in view-as mode neither: the banner says who is looking); and the page.
 *
 * - Links go to `paths.admin` in dealer mode and `paths.viewAs(tenantId)` in view-as mode.
 * - It owns each page's h1 and document title (the page's name from the table); pages render neither and never move focus. The frame
 *   moves focus to the new h1 on every change of page (not on a fresh load). An address in the area that is no page gets the child
 *   route's own not-found page.
 * - The dealer's name comes from the overview (`useAdminOverview`); until it arrives, or if it fails, the line reads "Your
 *   dealership" (the overview page shows the failure and "Try again").
 * - In dealer mode, a read refused because the person is no longer an administrator replaces the menu and the page with a plain
 *   explanation and re-checks who they are (`auth.refresh()`, once); the guard then takes them to their start page, where it is said
 *   again. A read refused because the account may no longer use DealerDynamo re-checks too, which leads to the access-denied page.
 */
export function AdminShell({ banner, today: fixedToday }: AdminShellProps) {
  const area = useAdminArea();
  const auth = useAuth();
  const { pathname } = useLocation();
  const overview = useAdminOverview();
  const access = useAreaAccess();
  const today = useViewerToday(fixedToday);
  const areaPaths = useAdminAreaPaths();
  const rechecked = useRef(false);

  useEffect(() => {
    if (access === "ok" || rechecked.current) return;
    rechecked.current = true;
    void auth.refresh();
  }, [access, auth]);

  const current = adminPages.find((entry) => matchPath({ path: areaPaths[entry.page], end: true }, pathname) !== null);
  const accessLost = access === "adminRemoved";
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
            <li>
              <ComingMenuItem>Chat with DealerDynamo (coming)</ComingMenuItem>
            </li>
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
        <AccessLost />
      ) : (
        <>
          {current !== undefined && <AreaPageHeader label={current.label} />}
          <Outlet context={context} />
        </>
      )}
    </ConsoleFrame>
  );
}
