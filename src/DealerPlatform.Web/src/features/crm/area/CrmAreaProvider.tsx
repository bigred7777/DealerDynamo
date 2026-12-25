import { useCallback, useEffect, useLayoutEffect, useMemo, useState, type ReactNode } from "react";
import { systemNow } from "../../../app/clock";
import { can as canAt, crmStores } from "../../../app/crmAccess";
import { readStoreChoice, writeStoreChoice } from "../../../app/crmStoreChoice";
import { LoadingPage } from "../../../app/guardViews";
import { useAuth } from "../../../app/useAuth";
import { isKnownZone } from "../crmTime";
import { defaultAppointmentFilters, type AppointmentFilters } from "../appointments/appointmentListParams";
import { defaultDashboardRange, type DashboardRange } from "../dashboard/dashboardRange";
import { defaultLeadFilters, type LeadFilters } from "../leads/leadListParams";
import { defaultDayChoice, type DayChoice } from "../showroom/showroomDay";
import { defaultTaskFilters } from "../tasks/taskListParams";
import {
  CrmAreaContext,
  type CrmAreaValue,
  type CustomerSearch,
  type CustomerSearchMemory,
  type LeadFilterMemory,
  type ListMemory,
  type OpenHistories,
  type StoreFilters,
} from "./crmAreaContext";
import { chooseStore } from "./storeChoice";

export interface CrmAreaProviderProps {
  /** The clock (tests pass a fixed one). Default: the real clock, the area's one marked exception to the injected-clock rule. */
  now?: () => Date;
  /** The viewer's own IANA time zone (tests pass one). Default: the browser's. */
  viewerZone?: string;
  children: ReactNode;
}

const noLeadFilters: StoreFilters<LeadFilters> = { storeId: undefined, filters: defaultLeadFilters };
const noAppointmentFilters: StoreFilters<AppointmentFilters> = { storeId: undefined, filters: defaultAppointmentFilters };
const noDashboardRange: StoreFilters<DashboardRange> = { storeId: undefined, filters: defaultDashboardRange };
const noShowroomDay: StoreFilters<DayChoice> = { storeId: undefined, filters: defaultDayChoice };

/** A box in memory only, holding one value (a list's remembered state). */
function memoryBox<T>(initial: T): ListMemory<T> {
  let kept = initial;
  return {
    read: () => kept,
    keep: (value) => {
      kept = value;
    },
  };
}

const browserZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone;
const same = (a: string | undefined, b: string | undefined) => a !== undefined && b !== undefined && a.toLowerCase() === b.toLowerCase();

/**
 * The CRM area's state (inside `RequireCrmUser`, so the person is a signed-in dealership user with CRM access): the selected store and
 * everything `useCrmArea` gives. The store is the kept choice (`storeChoice.ts`) when `/api/me` still lists it as one of the person's
 * CRM stores, else the default store. When `/api/me` is read again and the store being shown has gone, the area moves to the default
 * store and says so once (`storeLostFor`); a stale choice found on arrival is replaced without a word. The session forgets the choice
 * when it ends (`AuthProvider`, `src/app/crmStoreChoice.ts`).
 */
export function CrmAreaProvider(props: CrmAreaProviderProps) {
  const userId = useAuth().user?.userId;
  // Keyed by the person (final review B Minor 8): when the signed-in account changes in place (a check found someone else), the whole
  // area starts again, so nothing of the previous person's state stays: the store choice, the lists' memories, and what the pages
  // under it hold (a search typed, a draft, an open dialog).
  return <CrmAreaState key={userId?.toLowerCase() ?? ""} {...props} />;
}

function CrmAreaState({ now = systemNow, viewerZone: givenZone, children }: CrmAreaProviderProps) {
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

  const setStore = useCallback((id: string) => {
    setStoreLostFor(undefined);
    setWanted(id);
  }, []);
  const dismissStoreLost = useCallback(() => {
    setStoreLostFor(undefined);
  }, []);

  // The Customers list's last search, in memory only (a box made once, read and written by the list); a new person starts with none
  // (the area is made again for them).
  const [customerSearch] = useState<CustomerSearchMemory>(() => {
    let kept: CustomerSearch = { text: "", page: 1 };
    return {
      read: () => kept,
      keep: (search) => {
        kept = search;
      },
    };
  });
  // The Leads list's last filters, the same way.
  const [leadFilters] = useState<LeadFilterMemory>(() => memoryBox(noLeadFilters));
  const [taskFilters] = useState(() => memoryBox(defaultTaskFilters));
  const [appointmentFilters] = useState(() => memoryBox(noAppointmentFilters));
  const [dashboardRange] = useState(() => memoryBox(noDashboardRange));
  const [showroomDay] = useState(() => memoryBox(noShowroomDay));
  // The customers whose History is on screen (a count per id, so two mounts of one History do not undo each other).
  const [openHistories] = useState<OpenHistories>(() => {
    const open = new Map<string, number>();
    return {
      add: (customerId) => {
        const id = customerId.toLowerCase();
        open.set(id, (open.get(id) ?? 0) + 1);
        return () => {
          const left = (open.get(id) ?? 1) - 1;
          if (left <= 0) open.delete(id);
          else open.set(id, left);
        };
      },
      has: (customerId) => open.has(customerId.toLowerCase()),
    };
  });

  const [latestMe] = useState(() => memoryBox(me));
  useLayoutEffect(() => {
    latestMe.keep(me);
  }, [latestMe, me]);
  const canNow = useCallback(
    (code: string, rooftopId: string) => {
      const person = latestMe.read();
      return person !== undefined && canAt(person, code, rooftopId);
    },
    [latestMe],
  );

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
      canNow,
      canAnywhere: (code) => me.rooftops.some((s) => s.permissions.includes(code)),
      now,
      storeZone: storeHasZone ? store.timeZone : viewerZone,
      storeHasZone,
      viewerZone,
      storeLostFor,
      dismissStoreLost,
      customerSearch,
      leadFilters,
      taskFilters,
      appointmentFilters,
      dashboardRange,
      showroomDay,
      openHistories,
    };
  }, [me, store, setStore, canNow, now, viewerZone, storeLostFor, dismissStoreLost, customerSearch, leadFilters, taskFilters, appointmentFilters, dashboardRange, showroomDay, openHistories]);

  if (value === undefined) {
    // Only between a lost right and the guard taking the person away.
    return <LoadingPage />;
  }
  return <CrmAreaContext value={value}>{children}</CrmAreaContext>;
}
