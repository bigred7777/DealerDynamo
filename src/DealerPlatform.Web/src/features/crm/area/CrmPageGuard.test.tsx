import { screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import type { CrmPageRoutes } from "../../../app/routes";
import { renderCrmArea } from "../../../test/crmArea";
import { fakeMe } from "../../../test/fakeAccount";
import { crmStore, crmStoreIds, managerCodes, salespersonCodes } from "../../../test/fixtures/crm";
import { appSettled } from "../../../test/settled";
import type { MeRooftop } from "../crmTypes";

/** Stand-in pages under the guards: each shows a heading naming its page. */
const stand = (name: string, path: string) => [{ path, element: <h1>Test: {name} page</h1> }];
const pages: CrmPageRoutes = {
  leads: stand("Leads", "leads"),
  customers: [...stand("Customers", "customers"), ...stand("Customer", "customers/:customerId")],
  tasks: stand("Tasks", "tasks"),
  appointments: stand("Appointments", "appointments"),
  showroom: stand("Showroom", "showroom"),
  dashboard: stand("Dashboard", "dashboard"),
  lead: stand("Lead", "leads/:leadId"),
  newLead: stand("New lead", "leads/new"),
  newCustomer: stand("New customer", "customers/new"),
};
const aLead = "/crm/leads/7a3c1f52-0d4e-4b8a-9c61-2f5e8d9b0a14";
const aCustomer = "/crm/customers/3b9e2a71-5c4d-4e8f-a1b2-6d7c8e9f0a15";

const harbor = (permissions: string[]) => crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", permissions });
const bay = (permissions: string[]) => crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", permissions });

interface Visit {
  who: string;
  stores: MeRooftop[];
  /** The kept store, when it is not the default one. */
  kept?: string;
  path: string;
  /** The stand-in page's name, or undefined for the area's not-found page. */
  shows: string | undefined;
}

const customersOnly = [harbor(["customer.read"])];
const leadReadOnly = [harbor(["lead.read"])];
const salesperson = [harbor(salespersonCodes)];
const manager = [harbor(managerCodes)];
// Leads at Harbor, customers only at Bay, and Bay selected.
const workingAtBay = [harbor(["lead.read"]), bay(["customer.read"])];

const visits: Visit[] = [
  { who: "a customers-only person", stores: customersOnly, path: "/crm/leads", shows: undefined },
  { who: "a customers-only person", stores: customersOnly, path: "/crm/tasks", shows: undefined },
  { who: "a customers-only person", stores: customersOnly, path: "/crm/appointments", shows: undefined },
  { who: "a customers-only person", stores: customersOnly, path: "/crm/showroom", shows: undefined },
  { who: "a customers-only person", stores: customersOnly, path: "/crm/dashboard", shows: undefined },
  { who: "a customers-only person", stores: customersOnly, path: "/crm/customers", shows: "Customers" },
  { who: "a lead reader without customer.read", stores: leadReadOnly, path: "/crm/customers", shows: undefined },
  { who: "a salesperson", stores: salesperson, path: "/crm/leads", shows: "Leads" },
  { who: "a salesperson", stores: salesperson, path: "/crm/tasks", shows: "Tasks" },
  { who: "a salesperson", stores: salesperson, path: "/crm/appointments", shows: "Appointments" },
  { who: "a salesperson", stores: salesperson, path: "/crm/showroom", shows: "Showroom" },
  { who: "a lead reader without lead.write", stores: leadReadOnly, path: "/crm/showroom", shows: "Showroom" },
  { who: "a salesperson", stores: salesperson, path: "/crm/dashboard", shows: undefined },
  { who: "a manager", stores: manager, path: "/crm/dashboard", shows: "Dashboard" },
  { who: "a person working at a customers-only store", stores: workingAtBay, kept: crmStoreIds.bay, path: "/crm/leads", shows: undefined },
  { who: "a person working at a customers-only store", stores: workingAtBay, kept: crmStoreIds.bay, path: "/crm/appointments", shows: undefined },
  { who: "a person working at a customers-only store", stores: workingAtBay, kept: crmStoreIds.bay, path: "/crm/showroom", shows: undefined },
  { who: "a person working at a customers-only store", stores: workingAtBay, kept: crmStoreIds.bay, path: "/crm/tasks", shows: "Tasks" },
  // A record page is judged by "anywhere": the lead's own store decides, through the API, never the store selected now.
  { who: "a person working at a customers-only store", stores: workingAtBay, kept: crmStoreIds.bay, path: aLead, shows: "Lead" },
  { who: "a customers-only person", stores: customersOnly, path: aLead, shows: undefined },
  { who: "a lead reader without lead.write", stores: leadReadOnly, path: "/crm/leads/new", shows: undefined },
  { who: "a salesperson", stores: salesperson, path: "/crm/leads/new", shows: "New lead" },
  { who: "a customers-only person", stores: customersOnly, path: "/crm/customers/new", shows: undefined },
  { who: "a salesperson", stores: salesperson, path: "/crm/customers/new", shows: "New customer" },
  // The customer page: customer.read at any store (customers are the whole dealership's); New customer outranks it.
  { who: "a customers-only person", stores: customersOnly, path: aCustomer, shows: "Customer" },
  { who: "a person working at a customers-only store", stores: workingAtBay, kept: crmStoreIds.bay, path: aCustomer, shows: "Customer" },
  { who: "a lead reader without customer.read", stores: leadReadOnly, path: aCustomer, shows: undefined },
  { who: "a customer writer at another store", stores: [harbor(["customer.read"]), bay(["customer.read", "customer.write"])], path: "/crm/customers/new", shows: "New customer" },
];

describe("CrmPageGuard", () => {
  it.each(visits.map((visit) => ({ ...visit, sees: visit.shows === undefined ? "the not-found page" : `the ${visit.shows} page` })))(
    "A direct visit by $who to $path shows $sees", async ({ stores, kept, path, shows }) => {
    if (kept !== undefined) sessionStorage.setItem(`dd.crm.store.${fakeMe.userId}`, kept);
    const app = renderCrmArea(path, { stores, pages });
    const name = shows === undefined ? "Page not found" : `Test: ${shows} page`;
    expect(await screen.findByRole("heading", { level: 1, name })).toBeInTheDocument();
    expect(app.location()).toBe(path);
    await appSettled();
  });

  it("The_refusal_is_the_area_s_not_found_page_inside_the_shell", async () => {
    renderCrmArea("/crm/leads", { stores: customersOnly, pages });
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Main menu" })).toBeInTheDocument();
    expect(screen.queryByText("Test: Leads page")).not.toBeInTheDocument();
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
