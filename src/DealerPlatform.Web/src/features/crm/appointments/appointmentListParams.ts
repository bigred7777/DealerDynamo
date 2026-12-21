import { storeDayRange } from "../crmTime";

/**
 * The Appointments list's choices (design 5.2 screen 9): the store day shown ("" follows the store's today on the injected clock),
 * whose appointments ("" is the default: everyone's for a person who assigns leads at the store, else their own), and the page. They
 * live in the page's state and the area's memory only, never in the address, storage or history state; the one exception is My day's
 * "See all" link, whose `with=me` is read once (`presetFrom`) and then taken out of the address.
 */
export interface AppointmentFilters {
  day: string;
  whose: "" | "me" | "everyone";
  page: number;
}

/** One store day holds at most this many appointments on a page (the server's limit); more get a pager. */
export const appointmentPageSize = 100;

export const defaultAppointmentFilters: AppointmentFilters = { day: "", whose: "", page: 1 };

/** The choices an address brings: only My day's `with=me` (mine, the store's today). Undefined for any other address. */
export function presetFrom(search: string): AppointmentFilters | undefined {
  return new URLSearchParams(search).get("with") === "me" ? { ...defaultAppointmentFilters, whose: "me" } : undefined;
}

/** Whose appointments are shown: the person's choice, else everyone's for someone who assigns leads at the store and their own for others. */
export function whoseShown(filters: AppointmentFilters, canAssign: boolean): "me" | "everyone" {
  if (filters.whose !== "") return filters.whose;
  return canAssign ? "everyone" : "me";
}

/** The calendar day `n` days after `day` ("yyyy-MM-dd"; `n` may be negative). */
export function shiftDay(day: string, n: number): string {
  const [year = 0, month = 1, date = 1] = day.split("-").map(Number);
  const shifted = new Date(Date.UTC(year, month - 1, date + n));
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${String(shifted.getUTCFullYear())}-${pad(shifted.getUTCMonth() + 1)}-${pad(shifted.getUTCDate())}`;
}

/** What to start from on arriving at `storeId` with `kept` remembered: another store's page starts again at 1; the day and choice stay. */
export function arrivalAppointmentFilters(kept: { storeId: string | undefined; filters: AppointmentFilters }, storeId: string): AppointmentFilters {
  const sameStore = kept.storeId === undefined || kept.storeId.toLowerCase() === storeId.toLowerCase();
  return sameStore ? kept.filters : { ...kept.filters, page: 1 };
}

/** Whether two sets of choices list the same appointments (pages of one list). */
export function samePagesOf(a: AppointmentFilters, b: AppointmentFilters): boolean {
  return a.day === b.day && a.whose === b.whose;
}

export interface AppointmentListQuery {
  rooftopId: string;
  from: string;
  to: string;
  userId?: string;
  page: number;
  pageSize: number;
}

/**
 * The `listAppointments` query for a store day: from the store's midnight up to the next one (the server's `to` is exclusive, so the
 * day's end is sent as it is), with the person's id for "Mine".
 */
export function appointmentListQuery(storeId: string, day: string, whose: "me" | "everyone", userId: string, page: number, zone: string): AppointmentListQuery {
  const range = storeDayRange(day, zone);
  return { rooftopId: storeId, from: range.from, to: range.to, ...(whose === "me" ? { userId } : {}), page, pageSize: appointmentPageSize };
}
