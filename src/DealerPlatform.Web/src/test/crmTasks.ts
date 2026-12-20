import type { components } from "../api/schema";
import type { CrmAreaOptions } from "./crmArea";
import { fakeMe } from "./fakeAccount";
import { crmId, crmStore, crmStoreIds, managerCodes } from "./fixtures/crm";
import { customer360, type Customer360 } from "./fixtures/crmCustomers";
import { listedLead } from "./fixtures/crmLeads";

/**
 * Test support for the Tasks and Appointments pages (Task 15): tasks linked to leads at given stores, with the lead in both places the
 * fake reads it (the customer record, for the task rules, and the lead itself, for `getLead`), appointments at a store, and the
 * stores and people of the scenarios. Every value is made up: example.com addresses, 555 numbers, made-up names.
 */
type TaskItem = components["schemas"]["TaskItem"];
type AppointmentItem = components["schemas"]["AppointmentItem"];
type AssignablePerson = components["schemas"]["AssignablePerson"];
type OpportunityDetail = components["schemas"]["OpportunityDetail"];
type LeadDetail = components["schemas"]["LeadDetail"];

export const me: AssignablePerson = { userId: fakeMe.userId, displayName: fakeMe.displayName };
export const morgan: AssignablePerson = { userId: crmId("b0", 2), displayName: "Morgan Example" };
export const riley: AssignablePerson = { userId: crmId("b0", 3), displayName: "Riley Example" };
export const avery: AssignablePerson = { userId: crmId("b0", 4), displayName: "Avery Fictional" };

/** Harbor Motors (Eastern Time) for a salesperson; Bay Motors for a salesperson; the same stores for a manager; Bay read-only (BDC). */
export const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" });
export const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
export const harborManager = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", roles: ["SalesManager"], permissions: managerCodes });
export const bayManager = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", roles: ["SalesManager"], permissions: managerCodes });
export const bayReadOnly = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", roles: ["BDC"], permissions: ["customer.read", "lead.read"] });
/** Harbor Motors where the person may only read leads (and customers). */
export const harborReadOnly = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", roles: ["BDC"], permissions: ["customer.read", "lead.read"] });

/** Lead `n`'s id (as `listedLead(n)`), opportunity `n`'s id, customer `n`'s id. */
export const leadIdOf = (n: number) => listedLead(n).id;
export const opportunityIdOf = (n: number) => crmId("0f", n);
export const customerIdOf = (n: number) => customer360(n).id;
export const customerNameOf = (n: number) => {
  const c = customer360(n);
  return [c.firstName, c.lastName].filter((part) => part !== null).join(" ");
};

/**
 * Task `n`, mine, Open, a call due 4:00 PM Eastern on 18 Dec 2026, on customer `n` alone. Pass `leadId: leadIdOf(k)` (and put lead `k`
 * at a store with `taskWorld`) for a lead task.
 */
export function pageTask(n: number, overrides: Partial<TaskItem> = {}): TaskItem {
  return {
    id: crmId("7d", n),
    title: `Made-up task ${String(n)}`,
    type: "Call",
    priority: "Normal",
    status: "Open",
    dueAt: "2026-12-18T21:00:00Z",
    completedAt: null,
    assignedUserId: me.userId,
    customerId: customerIdOf(n),
    leadId: null,
    opportunityId: null,
    rowVersion: `AAAAAAAAD${String.fromCharCode(65 + (n % 26))}E=`,
    customerDisplayName: customerNameOf(n),
    assignedUserDisplayName: me.displayName,
    ...overrides,
  };
}

export interface TaskWorld {
  tasks?: TaskItem[];
  appointments?: AppointmentItem[];
  /** Lead `n` at a store (by lead number): the lead and its customer record carry the store. */
  leads?: Record<number, string>;
  /** Opportunity `n` at a store (by opportunity number), on customer `n`. */
  opportunities?: Record<number, string>;
  /** The people who can be given work at each store (by store id). */
  people?: Record<string, AssignablePerson[]>;
  /** More customers (for the customer search). */
  customers?: Customer360[];
}

/** The CRM fake's options for a world of tasks, leads and appointments. */
export function taskWorld(world: TaskWorld): NonNullable<CrmAreaOptions["crm"]> {
  const leads: LeadDetail[] = Object.entries(world.leads ?? {}).map(([n, store]) => listedLead(Number(n), { rooftopId: store, customerId: customerIdOf(Number(n)) }));
  const opportunities: OpportunityDetail[] = Object.entries(world.opportunities ?? {}).map(([n, store]) => ({
    id: opportunityIdOf(Number(n)),
    rooftopId: store,
    customerId: customerIdOf(Number(n)),
    leadId: null,
    stage: "Contacted",
    salespersonId: me.userId,
    managerId: null,
    expectedCloseDate: null,
    lostReason: null,
    dealId: null,
    closedAt: null,
    rowVersion: `AAAAAAAAF${n}E=`,
  }));
  const byCustomer = new Map<string, Customer360>();
  const customerFor = (n: number) => {
    const id = customerIdOf(n);
    const found = byCustomer.get(id) ?? customer360(n);
    byCustomer.set(id, found);
    return found;
  };
  for (const lead of leads) {
    const n = Number(Object.entries(world.leads ?? {}).find(([k]) => leadIdOf(Number(k)) === lead.id)?.[0]);
    const c = customerFor(n);
    c.leads.push({
      id: lead.id,
      rooftopId: lead.rooftopId,
      type: lead.type,
      status: lead.status,
      receivedAt: lead.receivedAt,
      assignedUserId: lead.assignedUserId,
      duplicateOfLeadId: null,
      assignedUserDisplayName: lead.assignedUserDisplayName,
    });
  }
  for (const [n, store] of Object.entries(world.opportunities ?? {})) {
    const c = customerFor(Number(n));
    c.opportunities.push({
      id: opportunityIdOf(Number(n)),
      rooftopId: store,
      leadId: null,
      stage: "Contacted",
      salespersonId: me.userId,
      expectedCloseDate: null,
      dealId: null,
      salespersonDisplayName: me.displayName,
    });
  }
  for (const task of world.tasks ?? []) {
    const n = Number.parseInt(task.customerId?.slice(-12) ?? "0", 16);
    if (task.customerId !== null && n > 0) customerFor(n);
  }
  return {
    customers: [...byCustomer.values(), ...(world.customers ?? [])],
    leads: { leads, opportunities },
    work: { tasks: world.tasks ?? [], appointments: world.appointments ?? [], people: Object.fromEntries(Object.entries(world.people ?? {}).map(([k, v]) => [k.toLowerCase(), v])) },
  };
}

/** Appointment `n` at Harbor Motors with the signed-in person, customer `n`, 9:00 to 10:00 AM Eastern on 18 Dec 2026 plus `n - 1` hours. */
export function pageAppointment(n: number, overrides: Partial<AppointmentItem> = {}): AppointmentItem {
  const start = Date.parse("2026-12-18T14:00:00Z") + (n - 1) * 3_600_000;
  return {
    id: crmId("ad", n),
    rooftopId: crmStoreIds.harbor,
    customerId: customerIdOf(n),
    type: "Sales",
    scheduledStart: new Date(start).toISOString(),
    scheduledEnd: new Date(start + 3_600_000).toISOString(),
    userId: me.userId,
    status: "Scheduled",
    notes: null,
    reminderDueAt: null,
    reminderSentAt: null,
    rowVersion: `AAAAAAAAH${String.fromCharCode(65 + (n % 26))}E=`,
    customerDisplayName: customerNameOf(n),
    userDisplayName: me.displayName,
    ...overrides,
  };
}

/** Everything kept in a storage area, as text (keys and values). */
export function storageText(storage: Storage): string {
  return Array.from({ length: storage.length }, (_, i) => `${storage.key(i) ?? ""}=${storage.getItem(storage.key(i) ?? "") ?? ""}`).join("\n");
}
