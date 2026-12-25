import { createContext } from "react";
import type { MeResponse } from "../../../app/authContext";
import type { MeRooftop } from "../crmTypes";
import type { AppointmentFilters } from "../appointments/appointmentListParams";
import type { DashboardRange } from "../dashboard/dashboardRange";
import type { LeadFilters } from "../leads/leadListParams";
import type { DayChoice } from "../showroom/showroomDay";
import type { TaskFilters } from "../tasks/taskListParams";

/**
 * What every CRM screen knows about who is working and where (design 5.1, 7, 8): the person (`/api/me`), the selected store and the
 * stores they may choose from, their permissions per store, the injected clock and the time zones.
 */
export interface CrmAreaValue {
  me: MeResponse;
  /** The selected store: My day, Leads, Appointments and the Dashboard work in it; on a customer page it is the store acted for. */
  store: MeRooftop;
  /** The stores the person may choose from (`lead.read` or `customer.read` there), by name. One store: no selector. */
  stores: MeRooftop[];
  /** Chooses the store (kept for the session). An id that is not one of `stores` gives the default store, so check it first. */
  setStore: (id: string) => void;
  /** Whether the person holds `code` at `rooftopId` (default: the selected store). Controls are shown only when this says yes. */
  can: (code: string, rooftopId?: string) => boolean;
  /** As `can`, as things stand at the moment of the call, also asked by a component that has gone (an answer that came after its store went). */
  canNow: (code: string, rooftopId: string) => boolean;
  /** Whether the person holds `code` at any store (Customers, Tasks). */
  canAnywhere: (code: string) => boolean;
  /** The clock: read the time only from here. */
  now: () => Date;
  /** The zone times are shown in: the store's own, or the viewer's when the store has none (or one this browser does not know). */
  storeZone: string;
  /** Whether the selected store has a time zone this browser knows. */
  storeHasZone: boolean;
  /** The viewer's own zone. */
  viewerZone: string;
  /** Set once when the kept store stopped being the person's while they worked: the store now shown instead. */
  storeLostFor: string | undefined;
  /** Clears `storeLostFor` (the shell does, when the person moves on). */
  dismissStoreLost: () => void;
  /**
   * The Customers list's last search and page, kept in memory only while the area is open (never in the address, storage or history
   * state), so Back from a customer shows the same list. Forgotten when the area closes, on reload and when the person changes.
   */
  customerSearch: CustomerSearchMemory;
  /**
   * The Leads list's last filters and page with the store they were for, in memory only on the same terms (never in the address,
   * storage or history state), so Back from a lead shows the same list. Forgotten when the area closes, on reload and when the person
   * changes. Arriving at another store starts from page 1 with what that store allows (Task 14 review I1).
   */
  leadFilters: LeadFilterMemory;
  /** The Tasks list's last filters and page (tasks ignore the store), in memory only on the same terms. */
  taskFilters: ListMemory<TaskFilters>;
  /** The Appointments list's last day, choice and page with the store they were for, in memory only on the same terms. */
  appointmentFilters: ListMemory<StoreFilters<AppointmentFilters>>;
  /**
   * The Dashboard's chosen days with the store they were chosen at, in memory only on the same terms (never in the address, storage or
   * history state). Another store, or another person, starts again from the default (the store's month to date).
   */
  dashboardRange: ListMemory<StoreFilters<DashboardRange>>;
  /** The Showroom's chosen day with the store it was chosen at, in memory only on the same terms. Another store starts from its today. */
  showroomDay: ListMemory<StoreFilters<DayChoice>>;
  /**
   * The customers whose History is on screen now (ids, in memory only): a reply from one of them is announced by that History, so the
   * live updates raise no toast for it (they still read it).
   */
  openHistories: OpenHistories;
}

export interface OpenHistories {
  /** Notes `customerId` as on screen; the returned function takes it off again (for an effect's clean-up). */
  add: (customerId: string) => () => void;
  has: (customerId: string) => boolean;
}

export interface CustomerSearch {
  text: string;
  page: number;
}

export interface CustomerSearchMemory {
  read: () => CustomerSearch;
  keep: (search: CustomerSearch) => void;
}

/** A list's remembered state, in memory only: a box made once by the area, read on arrival and written as the list changes. */
export interface ListMemory<T> {
  read: () => T;
  keep: (value: T) => void;
}

/** A store list's filters and the store they were applied at (undefined: none applied yet). */
export interface StoreFilters<T> {
  storeId: string | undefined;
  filters: T;
}

export type LeadFilterMemory = ListMemory<StoreFilters<LeadFilters>>;

export const CrmAreaContext = createContext<CrmAreaValue | undefined>(undefined);
