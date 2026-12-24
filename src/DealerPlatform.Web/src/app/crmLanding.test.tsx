import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea } from "../test/crmArea";
import { fakeAccountServer, fakeMe } from "../test/fakeAccount";
import { fakeAdminServer } from "../test/fixtures/admin";
import { crmStore, exampleStore, fakeCrmServer, managerCodes } from "../test/fixtures/crm";
import { renderApp } from "../test/renderApp";
import { server } from "../test/server";
import { appSettled } from "../test/settled";

/**
 * Where each kind of person lands, and what the menus offer them (CRM daily work design 5.1, 10.6, 10.7): through the app's own route
 * table and guards.
 */
const menuLinks = () =>
  within(screen.getByRole("navigation", { name: "Main menu" }))
    .getAllByRole("link")
    .map((link) => link.textContent);
const customersOnly = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read", "customer.write"] });

describe("CRM landing", () => {
  it("A_salesperson_lands_on_My_day", async () => {
    for (const start of ["/", "/welcome"]) {
      const app = renderCrmArea(start);
      expect(await screen.findByRole("heading", { level: 1, name: "My day" })).toBeInTheDocument();
      expect(app.location()).toBe("/crm");
      await waitFor(() => {
        expect(document.title).toBe("My day · DealerDynamo");
      });
      await appSettled();
      app.unmount();
    }
  });

  it("A_customers_only_person_lands_on_chat_whose_menu_has_CRM", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/", { stores: [customersOnly] });
    expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
    expect(app.location()).toBe("/chat");
    expect(menuLinks()).toEqual(["Colleagues", "CRM"]);
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(screen.getByRole("link", { name: "CRM" }));
    await waitFor(() => {
      expect(app.location()).toBe("/crm/customers");
    });
    expect(await screen.findByRole("heading", { level: 1, name: "Customers" })).toBeInTheDocument();
    await appSettled();
    expect(app.crm.myDayReads()).toBe(0);
  });

  it("A_person_without_CRM_permissions_lands_on_chat_without_a_CRM_link_and_cannot_open_the_area", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full" }).handlers);
    const crm = fakeCrmServer({ stores: fakeMe.rooftops });
    server.use(...crm.handlers);
    const app = renderApp("/");
    expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
    expect(menuLinks()).toEqual(["Colleagues"]);
    app.unmount();

    const again = renderApp("/crm");
    expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
    expect(again.location()).toBe("/chat");
    await appSettled();
    expect(crm.requests).toEqual([]);
  });

  it("An_administrator_lands_on_administration_whose_menu_has_CRM", async () => {
    const user = userEvent.setup();
    server.use(...fakeAdminServer({ tenantId: fakeMe.tenantId, caller: "dealerAdmin" }).handlers);
    const app = renderCrmArea("/", { admin: true, stores: [crmStore({ ...exampleStore, permissions: managerCodes })] });
    expect(await screen.findByRole("heading", { level: 1, name: "Overview" })).toBeInTheDocument();
    expect(app.location()).toBe("/admin");
    const links = menuLinks();
    expect(links.slice(-2)).toEqual(["CRM", "Chat"]);
    expect(within(screen.getByRole("navigation", { name: "Main menu" })).getAllByRole("listitem")).toHaveLength(10);
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();

    // In chat the administrator's menu offers CRM, then Administration.
    await user.click(screen.getByRole("link", { name: "Chat" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
    expect(menuLinks()).toEqual(["Colleagues", "CRM", "Administration"]);

    // And into the CRM, with Administration at the end of its menu.
    await user.click(screen.getByRole("link", { name: "CRM" }));
    expect(await screen.findByRole("heading", { level: 1, name: "My day" })).toBeInTheDocument();
    expect(menuLinks()).toEqual(["My day", "Leads", "Customers", "Tasks", "Appointments", "Showroom", "Dashboard", "Chat", "Administration"]);
  });

  it("Staff_land_on_dealers_and_are_sent_there_from_the_CRM", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    const crm = fakeCrmServer();
    server.use(...crm.handlers);
    const app = renderApp("/crm");
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
    await appSettled();
    expect(crm.requests).toEqual([]);
  });

  it("An_unknown_address_in_the_area_gets_the_area_s_not_found_page", async () => {
    const app = renderCrmArea("/crm/nothing-here");
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Main menu" })).toBeInTheDocument();
    await appSettled();
    expect(app.crm.myDayReads()).toBe(0);
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
