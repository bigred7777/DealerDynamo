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
  customers: stand("Customers", "customers"),
  tasks: stand("Tasks", "tasks"),
  appointments: stand("Appointments", "appointments"),
  dashboard: stand("Dashboard", "dashboard"),
};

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
  { who: "a customers-only person", stores: customersOnly, path: "/crm/dashboard", shows: undefined },
  { who: "a customers-only person", stores: customersOnly, path: "/crm/customers", shows: "Customers" },
  { who: "a lead reader without customer.read", stores: leadReadOnly, path: "/crm/customers", shows: undefined },
  { who: "a salesperson", stores: salesperson, path: "/crm/leads", shows: "Leads" },
  { who: "a salesperson", stores: salesperson, path: "/crm/tasks", shows: "Tasks" },
  { who: "a salesperson", stores: salesperson, path: "/crm/appointments", shows: "Appointments" },
  { who: "a salesperson", stores: salesperson, path: "/crm/dashboard", shows: undefined },
  { who: "a manager", stores: manager, path: "/crm/dashboard", shows: "Dashboard" },
  { who: "a person working at a customers-only store", stores: workingAtBay, kept: crmStoreIds.bay, path: "/crm/leads", shows: undefined },
  { who: "a person working at a customers-only store", stores: workingAtBay, kept: crmStoreIds.bay, path: "/crm/appointments", shows: undefined },
  { who: "a person working at a customers-only store", stores: workingAtBay, kept: crmStoreIds.bay, path: "/crm/tasks", shows: "Tasks" },
];

describe("CrmPageGuard", () => {
  it.each(visits)("A direct visit by $who to $path shows $shows", async ({ stores, kept, path, shows }) => {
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
