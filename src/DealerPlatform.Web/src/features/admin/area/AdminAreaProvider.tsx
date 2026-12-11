import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useMemo, type ReactNode } from "react";
import { AdminAreaContext, type AdminAreaContextValue } from "./AdminAreaContext";
import { adminPrefix, retainAdminPrefix } from "./adminKeys";

export interface AdminAreaProviderProps {
  /** Who is looking and how requests travel. Give a stable value (memoized): the screens read it through `useAdminArea`. */
  value: AdminAreaContextValue;
  children: ReactNode;
}

/**
 * The area's one provider, under the dealer's own, the view-as one and the tests' ones. It owns the area's cached data: on mount
 * and whenever the dealer, session or mode changes, the queries of every other area prefix are removed; once it unmounts (and no
 * provider for the same prefix has mounted again), its own are removed. So leaving the area, switching dealer and stopping a view
 * leave nothing of the previous dealer in the cache, and late answers are dropped (see `adminFence`).
 */
export function AdminAreaProvider({ value, children }: AdminAreaProviderProps) {
  const queryClient = useQueryClient();
  const { mode, tenantId, sessionId } = value;
  const prefix = useMemo(() => adminPrefix({ mode, tenantId, sessionId }), [mode, tenantId, sessionId]);
  useEffect(() => retainAdminPrefix(queryClient, prefix), [queryClient, prefix]);
  return <AdminAreaContext value={value}>{children}</AdminAreaContext>;
}
