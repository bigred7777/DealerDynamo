import { useMemo, type ReactNode } from "react";
import { useAuth } from "../../../app/useAuth";
import { dealerArea } from "./AdminAreaContext";
import { AdminAreaProvider } from "./AdminAreaProvider";

/**
 * The area for the signed-in dealership user (`useAuth().user`): dealer mode, nothing extra on requests, every right. Renders
 * nothing while nobody, or a staff member, is signed in (the route guards decide who reaches it).
 */
export function DealerAdminProvider({ children }: { children: ReactNode }) {
  const auth = useAuth();
  const user = auth.state === "dealerUser" ? auth.user : undefined;
  const tenantId = user?.tenantId;
  const viewerName = user?.displayName ?? null;
  const value = useMemo(() => (tenantId === undefined ? undefined : dealerArea({ tenantId, viewerName })), [tenantId, viewerName]);
  if (value === undefined) {
    return null;
  }
  return <AdminAreaProvider value={value}>{children}</AdminAreaProvider>;
}
