import { Navigate, Outlet, useLocation, useParams } from "react-router";
import { NotFoundPage } from "./NotFoundPage";
import { isTenantId, paths } from "./paths";

/**
 * The `/dealers/:tenantId` layout route: its child pages render only for a `tenantId` that is a tenant id (a UUID). Anything else
 * gets the not-found page, without asking the API. Task 10's dealer layout takes this place and keeps the check.
 */
export function RequireTenantId() {
  const { tenantId } = useParams();
  return isTenantId(tenantId) ? <Outlet /> : <NotFoundPage />;
}

/** `/dealers/:tenantId` itself: the dealer's page opens on the texting tab. Router state is passed on (the new-dealer page's news). */
export function DealerHomeRedirect() {
  const { tenantId = "" } = useParams();
  const { state } = useLocation() as { state: unknown };
  return <Navigate to={paths.dealerTexting(tenantId)} replace state={state} />;
}
