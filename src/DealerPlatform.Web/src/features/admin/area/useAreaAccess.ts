import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useMemo, useState, useSyncExternalStore } from "react";
import { ApiError, problemType } from "../../../api/problem";
import { useAdminArea } from "./AdminAreaContext";
import { adminPrefix } from "./adminKeys";
import { sessionEndReasonOf } from "./sessionEnd";

/**
 * Whether the dealership user may still use the area, as its reads have found out:
 * - `ok`;
 * - `adminRemoved`: a read of the admin endpoints was refused 403 `forbidden` (their permission filter: no longer `tenant.admin` at
 *   every store, so no longer an administrator). The settings read needs another permission (`crm.configure`), so its 403
 *   `forbidden` is not counted: the settings page explains it itself;
 * - `accountRefused`: a read was refused 403 `tenant-access-denied` (the user or the dealer is no longer active).
 * Only in dealer mode: in view-as mode refusals end the session instead (`onSessionLost`), and this is always `ok`.
 */
export type AreaAccess = "ok" | "adminRemoved" | "accountRefused";

const forbidden = problemType("forbidden");
const tenantAccessDenied = problemType("tenant-access-denied");
/** The reads whose 403 `forbidden` means the administrator right is gone. */
const adminReadPrefix = "/api/admin/";

function accessOf(error: unknown): AreaAccess {
  if (!(error instanceof ApiError) || error.status !== 403 || sessionEndReasonOf(error) !== undefined) return "ok";
  if (error.type === tenantAccessDenied) return "accountRefused";
  if (error.type === forbidden) return "adminRemoved";
  return "ok";
}

/**
 * The area's access as its cached reads show it (every query under this area's prefix), watched through the query cache, so no page
 * has to report anything. Once something other than `ok` is seen it is kept for as long as the caller stays mounted: a later
 * success (a refetch on focus) does not bring the area back under the person while the app re-checks who they are.
 */
export function useAreaAccess(): AreaAccess {
  const area = useAdminArea();
  const cache = useQueryClient().getQueryCache();
  const { mode, tenantId, sessionId } = area;
  const prefix = useMemo(() => adminPrefix({ mode, tenantId, sessionId }), [mode, tenantId, sessionId]);
  const dealerMode = mode === "dealer";
  const subscribe = useCallback((onChange: () => void) => cache.subscribe(onChange), [cache]);
  const read = useCallback((): AreaAccess => {
    if (!dealerMode) return "ok";
    let found: AreaAccess = "ok";
    for (const query of cache.findAll({ queryKey: prefix })) {
      const access = accessOf(query.state.error);
      // The key is `adminKey(area, path, params)`: the path follows the four parts of the prefix.
      const path = query.queryKey[prefix.length];
      if (access === "adminRemoved" && !(typeof path === "string" && path.startsWith(adminReadPrefix))) continue;
      // A refused account outweighs a removed right: the person cannot use DealerDynamo at all.
      if (access === "accountRefused") return access;
      if (access === "adminRemoved") found = access;
    }
    return found;
  }, [cache, prefix, dealerMode]);
  const seen = useSyncExternalStore(subscribe, read, read);
  const [kept, setKept] = useState<AreaAccess>("ok");
  if (seen !== "ok" && kept !== seen && kept !== "accountRefused") {
    // Following what the cache shows during render (the accepted pattern), and keeping it.
    setKept(seen);
  }
  return kept === "ok" ? seen : kept;
}
