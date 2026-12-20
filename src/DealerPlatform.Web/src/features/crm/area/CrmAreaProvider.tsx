import { useCallback, useEffect, useMemo, useState, type ReactNode } from "react";
import { systemNow } from "../../../app/clock";
import { can as canAt, crmStores } from "../../../app/crmAccess";
import { LoadingPage } from "../../../app/guardViews";
import { useAuth } from "../../../app/useAuth";
import { isKnownZone } from "../crmTime";
import { CrmAreaContext, type CrmAreaValue } from "./crmAreaContext";
import { chooseStore, forgetStoreChoice, readStoreChoice, writeStoreChoice } from "./storeChoice";

export interface CrmAreaProviderProps {
  /** The clock (tests pass a fixed one). Default: the real clock, the area's one marked exception to the injected-clock rule. */
  now?: () => Date;
  /** The viewer's own IANA time zone (tests pass one). Default: the browser's. */
  viewerZone?: string;
  children: ReactNode;
}

const browserZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone;
const same = (a: string | undefined, b: string | undefined) => a !== undefined && b !== undefined && a.toLowerCase() === b.toLowerCase();

/**
 * The CRM area's state (inside `RequireCrmUser`, so the person is a signed-in dealership user with CRM access): the selected store and
 * everything `useCrmArea` gives. The store is the kept choice (`storeChoice.ts`) when `/api/me` still lists it as one of the person's
 * CRM stores, else the default store. When `/api/me` is read again and the store being shown has gone, the area moves to the default
 * store and says so once (`storeLostFor`); a stale choice found on arrival is replaced without a word. Sign-out forgets the choice.
 */
export function CrmAreaProvider({ now = systemNow, viewerZone: givenZone, children }: CrmAreaProviderProps) {
  const auth = useAuth();
  const me = auth.user;
  const userId = me?.userId;
  const [wanted, setWanted] = useState<string | undefined>(() => (userId === undefined ? undefined : readStoreChoice(userId)));
  // The store last shown: if it disappears from /api/me, the person is told.
  const [shown, setShown] = useState<string | undefined>(undefined);
  const [storeLostFor, setStoreLostFor] = useState<string | undefined>(undefined);
  const store = me === undefined ? undefined : chooseStore(me, wanted);

  // Following /api/me during render (the accepted pattern): settle the choice on the store actually shown.
  if (store !== undefined) {
    if (shown !== undefined && same(shown, wanted) && !same(store.rooftopId, wanted)) {
      setStoreLostFor(store.name);
    }
    if (!same(shown, store.rooftopId)) setShown(store.rooftopId);
    if (!same(wanted, store.rooftopId)) setWanted(store.rooftopId);
  }

  const storeId = store?.rooftopId;
  useEffect(() => {
    if (userId !== undefined && storeId !== undefined) writeStoreChoice(userId, storeId);
  }, [userId, storeId]);

  const { beforeSignOut } = auth;
  useEffect(() => {
    if (userId === undefined) return undefined;
    return beforeSignOut(() => {
      forgetStoreChoice(userId);
      return Promise.resolve();
    });
  }, [beforeSignOut, userId]);

  const setStore = useCallback((id: string) => {
    setStoreLostFor(undefined);
    setWanted(id);
  }, []);
  const dismissStoreLost = useCallback(() => {
    setStoreLostFor(undefined);
  }, []);

  const viewerZone = givenZone ?? browserZone();
  const value = useMemo<CrmAreaValue | undefined>(() => {
    if (me === undefined || store === undefined) return undefined;
    const storeHasZone = isKnownZone(store.timeZone);
    return {
      me,
      store,
      stores: crmStores(me),
      setStore,
      can: (code, rooftopId = store.rooftopId) => canAt(me, code, rooftopId),
      canAnywhere: (code) => me.rooftops.some((s) => s.permissions.includes(code)),
      now,
      storeZone: storeHasZone ? store.timeZone : viewerZone,
      storeHasZone,
      viewerZone,
      storeLostFor,
      dismissStoreLost,
    };
  }, [me, store, setStore, now, viewerZone, storeLostFor, dismissStoreLost]);

  if (value === undefined) {
    // Only between a lost right and the guard taking the person away.
    return <LoadingPage />;
  }
  return <CrmAreaContext value={value}>{children}</CrmAreaContext>;
}
