import type { ReactNode } from "react";
import { crmAreaElement, crmAreaRoutesWith, routes, type CrmPageRoutes } from "../app/routes";
import type { components } from "../api/schema";
import { fakeAccountServer, type FakeAccountServer } from "./fakeAccount";
import { exampleStore, fakeCrmServer, type FakeCrmOptions, type FakeCrmServer } from "./fixtures/crm";
import { renderApp, type RenderAppResult } from "./renderApp";
import { withRouteChildren, withRouteElement } from "./routeTable";
import { server } from "./server";

type MeRooftop = components["schemas"]["MeRooftop"];

/** The CRM tests' clock: 18 Dec 2026, 10:00 AM Eastern (15:00 UTC). */
export const crmNow = () => new Date("2026-12-18T15:00:00Z");

export interface CrmAreaOptions {
  /** The stores `/api/me` lists. Default: one Salesperson store, Example Motors, Eastern Time (`exampleStore`). */
  stores?: MeRooftop[];
  /** The CRM fake's own options (My day per store). Its stores follow `stores`. */
  crm?: Omit<FakeCrmOptions, "stores">;
  /** Default `crmNow`. */
  now?: () => Date;
  /** The viewer's zone. Default "America/New_York" (the zone the tests run in). */
  viewerZone?: string;
  /** The session at the start: "full" (signed in, the default) or "none" (the sign-in page; sign in with the fake's details). */
  session?: "full" | "none";
  /** The person is their dealer's administrator. Default false. */
  admin?: boolean;
  /** Rendered beside the app (a location probe, a test-only navigator). */
  extra?: ReactNode;
  /** Pages to put under the area's page guards in place of the app's (stand-ins for a guard test). Default: the app's. */
  pages?: CrmPageRoutes;
}

export interface CrmAreaResult extends RenderAppResult {
  account: FakeAccountServer;
  crm: FakeCrmServer;
  /** Changes what `/api/me` and the CRM fake know of the person's stores (the app sees it at its next `/api/me` read). */
  setStores: (next: MeRooftop[]) => void;
}

/**
 * Renders the app at `route` signed in as a dealership user with `stores`, the CRM area on the test clock and viewer zone, and the CRM
 * fake answering. Later screen tasks extend `fakeCrmServer` with their reads.
 */
export function renderCrmArea(route: string, options: CrmAreaOptions = {}): CrmAreaResult {
  const stores = options.stores ?? [exampleStore];
  const account = fakeAccountServer({ kind: "dealerUser", session: options.session ?? "full", admin: options.admin ?? false, stores });
  const crm = fakeCrmServer({ ...options.crm, stores });
  server.use(...account.handlers, ...crm.handlers);
  const withArea = withRouteElement(routes, "/crm", crmAreaElement({ now: options.now ?? crmNow, viewerZone: options.viewerZone ?? "America/New_York" }));
  const table = options.pages === undefined ? withArea : withRouteChildren(withArea, "/crm", crmAreaRoutesWith(options.pages));
  const app = renderApp(route, options.extra, { routes: table });
  return {
    ...app,
    account,
    crm,
    setStores: (next) => {
      account.state.stores = next;
      crm.state.stores = next;
    },
  };
}
