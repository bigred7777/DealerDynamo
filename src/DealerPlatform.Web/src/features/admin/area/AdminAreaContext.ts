import { createContext, useContext } from "react";
import type { SessionEndReason } from "./sessionEnd";

/** What the area's screens may offer, by who is looking. The server refuses the rest regardless. */
interface AreaRights {
  /** Entering or replacing a provider's keys: the dealer's own administrators only. */
  canEnterKeys: boolean;
  /** Changing a dealer setting: the dealer, and staff viewing as the dealer (the one impersonated write). */
  canChangeSettings: boolean;
  /** Clearing a store's own value: the dealer only (staff do it in the staff console, with a reason). */
  canClearStoreValues: boolean;
  /** Inviting, changing, deactivating and reactivating people (user management): the dealer's own administrators only (U11). */
  canManagePeople: boolean;
}

interface AreaBase extends AreaRights {
  /** The dealer whose area this is. */
  tenantId: string;
  /** Who is looking, for the page's own words; null when unknown. */
  viewerName: string | null;
  /**
   * Called when an area request is refused with a session end reason (`sessionEndReasonOf`). The area's hooks call it and never
   * retry the refusal; the provider decides what to do (Task 10: stop the view and say why). `AdminAreaProvider` passes on only the
   * first call per session. It may still be called after the provider has started stopping the view (a refusal already on its
   * way), so it must be safe to call then.
   */
  onSessionLost: (reason: SessionEndReason) => void;
}

/** A dealership administrator in their own area: requests carry nothing extra. */
export interface DealerArea extends AreaBase {
  mode: "dealer";
  sessionId: null;
}

/** Staff viewing as the dealer: area requests on the allow-list carry the two impersonation headers. The session id is memory only. */
export interface ViewAsArea extends AreaBase {
  mode: "viewAs";
  sessionId: string;
}

/** Everything the area's screens know about who is looking and how requests travel. */
export type AdminAreaContextValue = DealerArea | ViewAsArea;

/** The rights of each mode (Global Constraints, decision 6). */
export const areaRights: Readonly<Record<AdminAreaContextValue["mode"], Readonly<AreaRights>>> = {
  dealer: { canEnterKeys: true, canChangeSettings: true, canClearStoreValues: true, canManagePeople: true },
  viewAs: { canEnterKeys: false, canChangeSettings: true, canClearStoreValues: false, canManagePeople: false },
};

/** The value for a dealership administrator's own area. */
export function dealerArea({ tenantId, viewerName }: { tenantId: string; viewerName: string | null }): DealerArea {
  return { mode: "dealer", tenantId, sessionId: null, viewerName, onSessionLost: () => undefined, ...areaRights.dealer };
}

/** The value for staff viewing as the dealer under `sessionId`. */
export function viewAsArea(options: {
  tenantId: string;
  sessionId: string;
  viewerName: string | null;
  onSessionLost: (reason: SessionEndReason) => void;
}): ViewAsArea {
  return { mode: "viewAs", ...options, ...areaRights.viewAs };
}

export const AdminAreaContext = createContext<AdminAreaContextValue | undefined>(undefined);

/** The area the calling screen is in. Only inside `AdminAreaProvider` (the dealer, view-as and test providers render one). */
export function useAdminArea(): AdminAreaContextValue {
  const area = useContext(AdminAreaContext);
  if (area === undefined) {
    throw new Error("useAdminArea() needs an AdminAreaProvider above it.");
  }
  return area;
}
