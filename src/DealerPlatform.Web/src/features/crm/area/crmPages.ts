import type { CrmAreaValue } from "./crmAreaContext";

/** Whether the person may use a CRM page, at the store selected now. */
export type CrmPageRule = (area: CrmAreaValue) => boolean;

/**
 * Who may use each CRM page (design 5.1, 5.2, 7). One set of rules for the menu (`CrmShell`) and for the pages' routes (`CrmPageGuard`),
 * so a page is offered exactly when it may be opened. My day, Leads, Appointments and Showroom need `lead.read` at the selected store; Tasks
 * `lead.read` at any store (tasks ignore the store); Customers `customer.read` at any store (the list is dealership-wide); the
 * Dashboard `lead.read` and `report.read` at the selected store.
 *
 * Pages with no menu entry are guarded too. A record page admits by "anywhere" only: the lead page (`lead.read` at any store) acts for
 * the lead's own store, never the selected one, and shows the area's not-found page itself when the API answers 404 for that record (a
 * lead at a store outside the person's). New lead needs `lead.write` and New customer `customer.write`, each at any store (the forms
 * offer only the stores that allow it).
 */
export const crmPageRules = {
  myDay: (a) => a.can("lead.read"),
  leads: (a) => a.can("lead.read"),
  customers: (a) => a.canAnywhere("customer.read"),
  tasks: (a) => a.canAnywhere("lead.read"),
  appointments: (a) => a.can("lead.read"),
  showroom: (a) => a.can("lead.read"),
  dashboard: (a) => a.can("lead.read") && a.can("report.read"),
  lead: (a) => a.canAnywhere("lead.read"),
  newLead: (a) => a.canAnywhere("lead.write"),
  newCustomer: (a) => a.canAnywhere("customer.write"),
} as const satisfies Record<string, CrmPageRule>;

export type CrmPageName = keyof typeof crmPageRules;
