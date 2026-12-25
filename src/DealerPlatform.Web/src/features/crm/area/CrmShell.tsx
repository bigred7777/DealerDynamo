import { useEffect, useRef, type ReactNode } from "react";
import { NavigationType, Outlet, useLocation, useNavigationType } from "react-router";
import { ConsoleFrame, MenuLink } from "../../../app/ConsoleFrame";
import { SignOutButton } from "../../../app/guardViews";
import { paths } from "../../../app/paths";
import shellStyles from "../../../app/Shell.module.css";
import { Banner } from "../../../ui";
import { crmWords } from "../crmWords";
import type { CrmAreaValue } from "./crmAreaContext";
import { crmPageRules } from "./crmPages";
import styles from "./CrmShell.module.css";
import { StoreSelector } from "./StoreSelector";
import { useCrmArea } from "./useCrmArea";
import { useCrmLive } from "./useCrmLive";

export interface CrmShellProps {
  /**
   * The way into the dealership's chat ("Chat" with its unread count), given by the route table. The area knows nothing of chat and
   * asks it for nothing. Leave it out for none.
   */
  chatEntry?: ReactNode;
}

/** One menu entry: its words, where it goes, whether it marks only its exact page, and whether the person may use it. */
interface Entry {
  label: string;
  to: string;
  end?: boolean;
  shown: (area: CrmAreaValue) => boolean;
}

/** The menu (design 5.1, 7): entries the person may not use are absent, never shown and then refused. The rules are `crmPageRules`. */
const crmMenu: readonly Entry[] = [
  { label: crmWords.menu.myDay, to: paths.crm.home, end: true, shown: crmPageRules.myDay },
  { label: crmWords.menu.leads, to: paths.crm.leads, shown: crmPageRules.leads },
  { label: crmWords.menu.customers, to: paths.crm.customers, shown: crmPageRules.customers },
  { label: crmWords.menu.tasks, to: paths.crm.tasks, shown: crmPageRules.tasks },
  { label: crmWords.menu.appointments, to: paths.crm.appointments, shown: crmPageRules.appointments },
  { label: crmWords.menu.showroom, to: paths.crm.showroom, shown: crmPageRules.showroom },
  { label: crmWords.menu.dashboard, to: paths.crm.dashboard, shown: crmPageRules.dashboard },
];

/**
 * The CRM area's frame (`ConsoleFrame`, shared with the other areas): "{dealership} CRM", the store selector (more than one store),
 * the menu, then "Chat" (the route table's slot) and "Administration" for administrators, the signed-in person and "Sign out", and the
 * page. Pages render their own header (`CrmPageHeader`). Focus moves to the new page's h1 on every change of page (the frame's rule).
 * The area's live updates (`useCrmLive`) run here, so no CRM push is acted on and no CRM toast is shown outside the area.
 */
export function CrmShell({ chatEntry }: CrmShellProps) {
  const area = useCrmArea();
  // Pushes refresh the area's lists and raise its toasts while the person is anywhere in the area (design 5.4).
  useCrmLive();
  const { me, storeLostFor, dismissStoreLost } = area;
  const { pathname } = useLocation();

  // The note about a lost store stays until the person goes to another page. A replace is the app's own redirect (`CrmHome` moving a
  // person who lost their only lead.read store on to Customers, a guard), not the person's: the note must survive it, or they are
  // moved with no word.
  const navigationType = useNavigationType();
  useEffect(() => {
    if (navigationType !== NavigationType.Replace) dismissStoreLost();
  }, [pathname, navigationType, dismissStoreLost]);

  // Another store replaces what the page shows (the person lost the last one, or followed "You're up" to another): focus that was in it
  // goes to the page's heading, never to the body. The store selector keeps its own.
  const storeId = area.store.rooftopId;
  const shownStore = useRef(storeId);
  useEffect(() => {
    if (shownStore.current === storeId) return;
    shownStore.current = storeId;
    if (document.activeElement === document.body) document.querySelector<HTMLElement>("main h1[tabindex]")?.focus();
  }, [storeId]);

  const name = me.tenantName !== "" ? me.tenantName : crmWords.yourDealership;
  return (
    <ConsoleFrame
      product={
        <>
          {name} <span className={shellStyles.productArea}>{crmWords.area}</span>
        </>
      }
      tools={area.stores.length > 1 ? <StoreSelector /> : undefined}
      menu={
        <>
          {crmMenu
            .filter((entry) => entry.shown(area))
            .map((entry) => (
              <li key={entry.to}>
                <MenuLink to={entry.to} end={entry.end ?? false}>
                  {entry.label}
                </MenuLink>
              </li>
            ))}
          {chatEntry !== undefined && chatEntry !== null && <li>{chatEntry}</li>}
          {me.isTenantAdmin && (
            <li>
              <MenuLink to={paths.admin.overview}>{crmWords.menu.administration}</MenuLink>
            </li>
          )}
        </>
      }
      account={
        <>
          <p className={shellStyles.signedInAs}>
            {crmWords.signedInAs} <span className={shellStyles.email}>{me.email}</span>
          </p>
          <SignOutButton />
        </>
      }
    >
      {/* Always present and empty until the note comes, so the note is announced (a status mounted with its words often is not). */}
      <div role="status" className={styles.notice}>
        {storeLostFor !== undefined && (
          <Banner tone="info" title={crmWords.store.lost} live={false}>
            {crmWords.store.nowShowing(storeLostFor)}
          </Banner>
        )}
      </div>
      <Outlet />
    </ConsoleFrame>
  );
}
