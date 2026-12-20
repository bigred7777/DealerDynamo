import { useEffect, type ReactNode } from "react";
import { Outlet, useLocation } from "react-router";
import { ConsoleFrame, MenuLink } from "../../../app/ConsoleFrame";
import { SignOutButton } from "../../../app/guardViews";
import { paths } from "../../../app/paths";
import shellStyles from "../../../app/Shell.module.css";
import { Banner } from "../../../ui";
import { crmWords } from "../crmWords";
import type { CrmAreaValue } from "./crmAreaContext";
import { StoreSelector } from "./StoreSelector";
import { useCrmArea } from "./useCrmArea";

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

/**
 * The menu (design 5.1, 7): entries the person may not use are absent, never shown and then refused. My day, Leads and Appointments
 * need `lead.read` at the selected store; Tasks `lead.read` at any store (tasks ignore the store); Customers `customer.read` at any
 * store (the list is dealership-wide); the Dashboard `lead.read` and `report.read` at the selected store.
 */
const crmMenu: readonly Entry[] = [
  { label: crmWords.menu.myDay, to: paths.crm.home, end: true, shown: (a) => a.can("lead.read") },
  { label: crmWords.menu.leads, to: paths.crm.leads, shown: (a) => a.can("lead.read") },
  { label: crmWords.menu.customers, to: paths.crm.customers, shown: (a) => a.canAnywhere("customer.read") },
  { label: crmWords.menu.tasks, to: paths.crm.tasks, shown: (a) => a.canAnywhere("lead.read") },
  { label: crmWords.menu.appointments, to: paths.crm.appointments, shown: (a) => a.can("lead.read") },
  { label: crmWords.menu.dashboard, to: paths.crm.dashboard, shown: (a) => a.can("lead.read") && a.can("report.read") },
];

/**
 * The CRM area's frame (`ConsoleFrame`, shared with the other areas): "{dealership} CRM", the store selector (more than one store),
 * the menu, then "Chat" (the route table's slot) and "Administration" for administrators, the signed-in person and "Sign out", and the
 * page. Pages render their own header (`CrmPageHeader`). Focus moves to the new page's h1 on every change of page (the frame's rule).
 */
export function CrmShell({ chatEntry }: CrmShellProps) {
  const area = useCrmArea();
  const { me, storeLostFor, dismissStoreLost } = area;
  const { pathname } = useLocation();

  // The note about a lost store is said once, on the page where it happened.
  useEffect(() => {
    dismissStoreLost();
  }, [pathname, dismissStoreLost]);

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
      {storeLostFor !== undefined && (
        <Banner tone="info" title={crmWords.store.lost}>
          {crmWords.store.nowShowing(storeLostFor)}
        </Banner>
      )}
      <Outlet />
    </ConsoleFrame>
  );
}
