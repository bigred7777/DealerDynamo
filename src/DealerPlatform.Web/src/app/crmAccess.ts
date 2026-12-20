import type { components } from "../api/schema";

type Me = components["schemas"]["MeResponse"];
type Store = components["schemas"]["MeRooftop"];

/**
 * What a dealership user may do in the CRM area (CRM daily work design 5.1 and 7), from the permission codes `/api/me` lists per store:
 * - `full`: `lead.read` at some store (they land on `/crm`, My day);
 * - `customers`: `customer.read` somewhere and `lead.read` nowhere (office, parts, finance: they land on chat and see Customers only);
 * - `none`: neither (no CRM link anywhere; `/crm` sends them to their start page).
 * Here in `src/app` because the landing rules, the guard and the chat menu need it, and they may not import the CRM feature.
 */
export type CrmAccess = "none" | "customers" | "full";

const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/** The CRM access of the signed-in person. */
export function crmAccessOf(me: Me): CrmAccess {
  if (me.rooftops.some((store) => store.permissions.includes("lead.read"))) return "full";
  if (me.rooftops.some((store) => store.permissions.includes("customer.read"))) return "customers";
  return "none";
}

/** Whether the person holds `code` at the store `rooftopId` (ids compared without regard to case). */
export function can(me: Me, code: string, rooftopId: string): boolean {
  return me.rooftops.some((store) => same(store.rooftopId, rooftopId) && store.permissions.includes(code));
}

const byName = (a: Store, b: Store) => a.name.localeCompare(b.name, "en") || a.rooftopId.localeCompare(b.rooftopId);

/** The stores where the person holds `code`, by name. */
export function storesWith(me: Me, code: string): Store[] {
  return me.rooftops.filter((store) => store.permissions.includes(code)).sort(byName);
}

/** The stores the CRM area can work in (`lead.read` or `customer.read` there), by name: what the store selector offers. */
export function crmStores(me: Me): Store[] {
  return me.rooftops.filter((store) => store.permissions.includes("lead.read") || store.permissions.includes("customer.read")).sort(byName);
}

/** The store the CRM area starts at: the first by name with `lead.read`, else the first with `customer.read`; none without either. */
export function defaultStore(me: Me): Store | undefined {
  return storesWith(me, "lead.read")[0] ?? storesWith(me, "customer.read")[0];
}
