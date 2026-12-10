import { Navigate, useLocation, useParams } from "react-router";
import { paths } from "./paths";

// The id check of `/dealers/:tenantId` is in its layout route, `DealerLayout` (features/dealers).

/** `/dealers/:tenantId` itself: the dealer's page opens on the texting tab. Router state is passed on (the new-dealer page's news). */
export function DealerHomeRedirect() {
  const { tenantId = "" } = useParams();
  const { state } = useLocation() as { state: unknown };
  return <Navigate to={paths.dealerTexting(tenantId)} replace state={state} />;
}
