import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useNavigate } from "react-router";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { sessionChannelName } from "../../../app/AuthProvider";
import { useAuth } from "../../../app/useAuth";
import { renderCrmArea } from "../../../test/crmArea";
import { fakeEmail, fakeMe, fakePassword, fakeTotp } from "../../../test/fakeAccount";
import { crmStore, crmStoreIds, emptyDay, exampleStore, fullDay, managerCodes } from "../../../test/fixtures/crm";
import { listedLead } from "../../../test/fixtures/crmLeads";
import { appSettled } from "../../../test/settled";

const menu = () => screen.getByRole("navigation", { name: "Main menu" });
const menuLinks = () => within(menu()).getAllByRole("link").map((link) => link.textContent);
const myDayHeading = () => screen.findByRole("heading", { level: 1, name: "My day" });
const storeSelect = () => screen.queryByRole("combobox", { name: "Store" });

const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" });
const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", timeZone: "America/Los_Angeles", permissions: managerCodes, roles: ["Sales Manager"] });
const storeKey = `dd.crm.store.${fakeMe.userId}`;

/** A test-only control that re-reads `/api/me`, as the app does when a read is refused. */
function Refresh() {
  const auth = useAuth();
  return (
    <button
      type="button"
      onClick={() => {
        void auth.refresh();
      }}
    >
      Test: read who I am again
    </button>
  );
}

/** A test-only link that navigates as the person does (a push). */
function GoTo({ to }: { to: string }) {
  const navigate = useNavigate();
  return (
    <button
      type="button"
      onClick={() => {
        void navigate(to);
      }}
    >
      Test: go to {to}
    </button>
  );
}

/** The store-lost note's live region: the shell's status region holding (or waiting for) the note. */
const noteRegion = () => screen.getAllByRole("status").find((region) => region.parentElement?.tagName === "MAIN");

describe("CrmShell", () => {
  it("Salesperson_menu_has_no_dashboard", async () => {
    renderCrmArea("/crm");
    await myDayHeading();
    expect(menuLinks()).toEqual(["My day", "Leads", "Customers", "Tasks", "Appointments", "Showroom", "Chat"]);
    expect(within(menu()).getByRole("link", { name: "My day" })).toHaveAttribute("aria-current", "page");
    expect(within(menu()).getByRole("link", { name: "Leads" })).toHaveAttribute("href", "/crm/leads");
    expect(screen.getByText(fakeEmail.dealerUser)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Sign out" })).toBeInTheDocument();
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Product_line_is_the_dealership_and_CRM", async () => {
    renderCrmArea("/crm");
    await myDayHeading();
    const header = menu().closest("header");
    expect(header).not.toBeNull();
    expect(within(header as HTMLElement).getByText("CRM").closest("p")).toHaveTextContent(`${fakeMe.tenantName} CRM`);
  });

  it("Manager_menu_has_dashboard", async () => {
    renderCrmArea("/crm", { stores: [crmStore({ ...exampleStore, permissions: managerCodes })] });
    await myDayHeading();
    expect(menuLinks()).toEqual(["My day", "Leads", "Customers", "Tasks", "Appointments", "Showroom", "Dashboard", "Chat"]);
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Customers_only_menu_is_customers_and_chat", async () => {
    const app = renderCrmArea("/crm", { stores: [crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read", "customer.write"] })] });
    await waitFor(() => {
      expect(app.location()).toBe("/crm/customers");
    });
    expect(menuLinks()).toEqual(["Customers", "Chat"]);
    expect(app.crm.myDayReads()).toBe(0);
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Office_with_report_read_and_no_lead_read_sees_customers_and_chat", async () => {
    const app = renderCrmArea("/crm", { stores: [crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read", "report.read"] })] });
    await waitFor(() => {
      expect(app.location()).toBe("/crm/customers");
    });
    expect(menuLinks()).toEqual(["Customers", "Chat"]);
  });

  it("Administrator_sees_administration", async () => {
    renderCrmArea("/crm", { admin: true });
    await myDayHeading();
    expect(menuLinks()).toEqual(["My day", "Leads", "Customers", "Tasks", "Appointments", "Showroom", "Chat", "Administration"]);
    expect(within(menu()).getByRole("link", { name: "Administration" })).toHaveAttribute("href", "/admin");
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("One_store_shows_no_selector", async () => {
    renderCrmArea("/crm");
    await myDayHeading();
    expect(storeSelect()).not.toBeInTheDocument();
  });

  it("Two_stores_show_the_selector_and_changing_it_reads_the_other_store", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm", { stores: [harbor, bay], crm: { myDay: { [bay.rooftopId]: emptyDay({ unowned: { items: [], total: 0 } }) } } });
    await myDayHeading();
    const select = storeSelect();
    expect(select).not.toBeNull();
    // By name: Bay Motors comes first, but the default is the first by name with lead.read, which both have: Bay Motors.
    expect(within(select as HTMLElement).getAllByRole("option").map((o) => o.textContent)).toEqual(["Bay Motors", "Harbor Motors"]);
    expect(select).toHaveDisplayValue("Bay Motors");
    await waitFor(() => {
      expect(app.crm.myDayReads(bay.rooftopId)).toBe(1);
    });
    expect(await screen.findByRole("heading", { level: 2, name: "Replies nobody owns" })).toBeInTheDocument();
    expect(menuLinks()).toContain("Dashboard");
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();

    await user.selectOptions(select as HTMLElement, "Harbor Motors");
    await waitFor(() => {
      expect(app.crm.myDayReads(harbor.rooftopId)).toBe(1);
    });
    await waitFor(() => {
      expect(screen.queryByRole("heading", { level: 2, name: "Replies nobody owns" })).not.toBeInTheDocument();
    });
    expect(menuLinks()).not.toContain("Dashboard");
    expect(sessionStorage.getItem(storeKey)).toBe(harbor.rooftopId);
    // Nothing about the store goes in the address.
    expect(app.location()).toBe("/crm");
    await appSettled();
    expect(app.crm.myDayReads()).toBe(2);
  });

  it("Kept_store_is_restored_on_arrival", async () => {
    sessionStorage.setItem(storeKey, harbor.rooftopId);
    const app = renderCrmArea("/crm", { stores: [harbor, bay] });
    await myDayHeading();
    expect(storeSelect()).toHaveDisplayValue("Harbor Motors");
    await appSettled();
    expect(app.crm.myDayReads(bay.rooftopId)).toBe(0);
    expect(app.crm.myDayReads(harbor.rooftopId)).toBe(1);
  });

  it("Kept_store_that_is_no_longer_theirs_on_arrival_is_replaced_silently", async () => {
    sessionStorage.setItem(storeKey, crmStoreIds.office);
    const app = renderCrmArea("/crm", { stores: [harbor, bay] });
    await myDayHeading();
    expect(storeSelect()).toHaveDisplayValue("Bay Motors");
    await waitFor(() => {
      expect(sessionStorage.getItem(storeKey)).toBe(bay.rooftopId);
    });
    expect(screen.queryByText("You no longer have access to the store you were working in.")).not.toBeInTheDocument();
    await appSettled();
    expect(app.crm.myDayReads(crmStoreIds.office)).toBe(0);
  });

  it("Kept_store_lost_while_working_falls_back_to_the_default_and_says_so", async () => {
    const user = userEvent.setup();
    sessionStorage.setItem(storeKey, harbor.rooftopId);
    const app = renderCrmArea("/crm", { stores: [harbor, bay], extra: <Refresh /> });
    await myDayHeading();
    expect(storeSelect()).toHaveDisplayValue("Harbor Motors");
    app.setStores([bay]);
    await user.click(screen.getByRole("button", { name: "Test: read who I am again" }));
    expect(await screen.findByText("You no longer have access to the store you were working in.")).toBeInTheDocument();
    expect(screen.getByText("Showing Bay Motors.")).toBeInTheDocument();
    // One store left: no selector.
    expect(storeSelect()).not.toBeInTheDocument();
    await waitFor(() => {
      expect(sessionStorage.getItem(storeKey)).toBe(bay.rooftopId);
    });
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it.each([
    ["Showroom", "/crm/showroom", () => screen.findByRole("button", { name: "Join the queue" })],
    ["Leads", "/crm/leads", async () => (await screen.findAllByRole("link", { name: /Jordan Sample/ }))[0]],
    ["My day", "/crm", async () => (await screen.findAllByRole("link", { name: /Jordan Sample/ }))[0]],
  ])("Losing_the_store_on_%s_moves_focus_to_the_heading_when_it_had_been_in_what_went", async (title, path, control) => {
    sessionStorage.setItem(storeKey, harbor.rooftopId);
    const app = renderCrmArea(path, {
      stores: [harbor, bay],
      extra: <Refresh />,
      crm: { myDay: { [harbor.rooftopId]: fullDay() }, leads: { leads: [listedLead(1, { rooftopId: harbor.rooftopId })] } },
    });
    const focused = await control();
    await appSettled();
    focused?.focus();
    expect(focused).toHaveFocus();
    app.setStores([bay]);
    // Pressed without moving focus, as a refused read asks again.
    act(() => {
      screen.getByText("Test: read who I am again").click();
    });
    expect(await screen.findByText("Showing Bay Motors.")).toBeInTheDocument();
    // The shell moves the focus just after what it says is on screen.
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1, name: title })).toHaveFocus();
    });
  });

  it("Losing_the_store_leaves_focus_that_is_still_somewhere", async () => {
    sessionStorage.setItem(storeKey, harbor.rooftopId);
    const app = renderCrmArea("/crm", { stores: [harbor, bay], extra: <Refresh /> });
    await myDayHeading();
    const tasks = within(menu()).getByRole("link", { name: "Tasks" });
    tasks.focus();
    app.setStores([bay]);
    act(() => {
      screen.getByText("Test: read who I am again").click();
    });
    expect(await screen.findByText("Showing Bay Motors.")).toBeInTheDocument();
    expect(tasks).toHaveFocus();
  });

  it("Zone_line_for_a_Pacific_viewer_and_not_for_an_Eastern_one", async () => {
    renderCrmArea("/crm", { viewerZone: "America/Los_Angeles" });
    await myDayHeading();
    expect(screen.getByText("Times are in Eastern Time, the store's time zone.")).toBeInTheDocument();
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("No_zone_line_for_an_Eastern_viewer", async () => {
    renderCrmArea("/crm", { viewerZone: "America/Detroit" });
    await myDayHeading();
    expect(screen.queryByText(/Times are in/)).not.toBeInTheDocument();
  });

  it("Zone_line_for_a_store_with_no_time_zone", async () => {
    renderCrmArea("/crm", { stores: [crmStore({ ...exampleStore, timeZone: "" })] });
    await myDayHeading();
    expect(screen.getByText("This store has no time zone set. Times are in your own time zone.")).toBeInTheDocument();
  });

  it("Sign_out_forgets_the_kept_store", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm", { stores: [harbor, bay] });
    await myDayHeading();
    await waitFor(() => {
      expect(sessionStorage.getItem(storeKey)).toBe(bay.rooftopId);
    });
    await act(async () => {
      await user.click(screen.getByRole("button", { name: "Sign out" }));
    });
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });
    expect(sessionStorage.getItem(storeKey)).toBeNull();
  });
  it("Store_lost_note_survives_the_redirect_the_loss_causes_and_is_announced", async () => {
    const user = userEvent.setup();
    // Harbor is the person's only lead.read store; at Bay they may only read customers.
    const bayCustomers = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", permissions: ["customer.read"], roles: ["Office"] });
    sessionStorage.setItem(storeKey, harbor.rooftopId);
    const app = renderCrmArea("/crm", {
      stores: [harbor, bayCustomers],
      extra: (
        <>
          <Refresh />
          <GoTo to="/crm/tasks" />
        </>
      ),
    });
    await myDayHeading();
    const region = noteRegion();
    expect(region).toBeDefined();
    expect(region).toBeEmptyDOMElement();

    app.setStores([bayCustomers]);
    await user.click(screen.getByRole("button", { name: "Test: read who I am again" }));
    // CrmHome moves them on to Customers (a replace): the note is still there, in the region that was already on the page.
    await waitFor(() => {
      expect(app.location()).toBe("/crm/customers");
    });
    expect(await screen.findByText("You no longer have access to the store you were working in.")).toBeInTheDocument();
    expect(noteRegion()).toBe(region);
    expect(region).toHaveTextContent(/You no longer have access to the store you were working in\.\s*Showing Bay Motors\./);
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();

    // A page the person goes to themselves: the note has been said.
    await user.click(screen.getByRole("button", { name: "Test: go to /crm/tasks" }));
    await waitFor(() => {
      expect(app.location()).toBe("/crm/tasks");
    });
    expect(screen.queryByText("You no longer have access to the store you were working in.")).not.toBeInTheDocument();
    expect(noteRegion()).toBe(region);
    expect(region).toBeEmptyDOMElement();
  });

  it("Zone_line_for_a_time_zone_the_browser_does_not_know", async () => {
    renderCrmArea("/crm", { stores: [crmStore({ ...exampleStore, timeZone: "Mars/Olympus" })] });
    await myDayHeading();
    expect(screen.getByText("This store has no time zone set. Times are in your own time zone.")).toBeInTheDocument();
    expect(screen.queryByText(/Mars/)).not.toBeInTheDocument();
  });

  it("Sign_out_from_chat_forgets_the_kept_store", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm", { stores: [harbor, bay] });
    await myDayHeading();
    await user.selectOptions(storeSelect() as HTMLElement, "Harbor Motors");
    await waitFor(() => {
      expect(sessionStorage.getItem(storeKey)).toBe(harbor.rooftopId);
    });
    await user.click(within(menu()).getByRole("link", { name: /^Chat/ }));
    await waitFor(() => {
      expect(app.location()).toBe("/chat");
    });
    // Out of the CRM area: nothing of it is mounted any more.
    expect(storeSelect()).not.toBeInTheDocument();
    expect(sessionStorage.getItem(storeKey)).toBe(harbor.rooftopId);
    await act(async () => {
      await user.click(screen.getByRole("button", { name: "Sign out" }));
    });
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });
    expect(sessionStorage.getItem(storeKey)).toBeNull();
  });

  it("A_session_that_expires_forgets_the_kept_store", async () => {
    const app = renderCrmArea("/crm", { stores: [harbor, bay] });
    await myDayHeading();
    await waitFor(() => {
      expect(sessionStorage.getItem(storeKey)).toBe(bay.rooftopId);
    });
    // The session has expired: the next read answers 401, and the app goes to sign-in with no sign-out click.
    app.account.state.session = "none";
    app.crm.state.failing = { status: 401, slug: "unauthenticated", title: "Sign-in required.", times: 1 };
    await act(async () => {
      await app.queryClient.invalidateQueries();
    });
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });
    expect(sessionStorage.getItem(storeKey)).toBeNull();
  });

  it("A_check_that_finds_nobody_signed_in_forgets_the_kept_store", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm", { stores: [harbor, bay], extra: <Refresh /> });
    await myDayHeading();
    await waitFor(() => {
      expect(sessionStorage.getItem(storeKey)).toBe(bay.rooftopId);
    });
    // Signed out elsewhere (another tab, the server): a check of who is signed in finds nobody.
    app.account.state.session = "none";
    await user.click(screen.getByRole("button", { name: "Test: read who I am again" }));
    await waitFor(() => {
      expect(sessionStorage.getItem(storeKey)).toBeNull();
    });
  });

  it("A_reload_that_finds_nobody_signed_in_forgets_the_kept_store", async () => {
    // The session ended while the tab was not running (expired overnight, a restored tab): the first check finds nobody.
    sessionStorage.setItem(storeKey, harbor.rooftopId);
    renderCrmArea("/crm", { stores: [harbor, bay], session: "none" });
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    await waitFor(() => {
      expect(sessionStorage.getItem(storeKey)).toBeNull();
    });
    await appSettled();
  });

  it("Signing_in_again_in_the_same_tab_starts_with_no_kept_store", async () => {
    const user = userEvent.setup();
    renderCrmArea("/crm", { stores: [harbor, bay], session: "none" });
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    // Left behind by an earlier session in this tab.
    sessionStorage.setItem(storeKey, harbor.rooftopId);
    await user.type(await screen.findByLabelText(/^Email address/), fakeEmail.dealerUser);
    await user.type(screen.getByLabelText(/^Password/), fakePassword);
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    await user.type(await screen.findByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Continue" }));
    await myDayHeading();
    expect(storeSelect()).toHaveDisplayValue("Bay Motors");
    await waitFor(() => {
      expect(sessionStorage.getItem(storeKey)).toBe(bay.rooftopId);
    });
    await appSettled();
  });

  it("Another_tab_signing_in_while_this_one_is_signed_out_forgets_the_kept_store", async () => {
    const app = renderCrmArea("/crm", { stores: [harbor, bay], session: "none" });
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    sessionStorage.setItem(storeKey, harbor.rooftopId);
    app.account.state.session = "full";
    act(() => {
      new BroadcastChannel(sessionChannelName).postMessage("started");
    });
    await waitFor(() => {
      expect(sessionStorage.getItem(storeKey)).not.toBe(harbor.rooftopId);
    });
    await appSettled();
  });

  it("An_account_found_in_place_of_another_does_not_inherit_its_store", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm", { stores: [harbor, bay], extra: <Refresh /> });
    await myDayHeading();
    await user.selectOptions(storeSelect() as HTMLElement, "Harbor Motors");
    await waitFor(() => {
      expect(sessionStorage.getItem(storeKey)).toBe(harbor.rooftopId);
    });
    // Someone else signed in in this browser: the next check of who is signed in finds them, with the same stores.
    const other = "00000000-0000-4000-8000-0000000000b2";
    app.account.state.userId = other;
    await user.click(screen.getByRole("button", { name: "Test: read who I am again" }));
    await waitFor(() => {
      expect(sessionStorage.getItem(`dd.crm.store.${other}`)).toBe(bay.rooftopId);
    });
    expect(sessionStorage.getItem(storeKey)).toBeNull();
    expect(storeSelect()).toHaveDisplayValue("Bay Motors");
    await appSettled();
  });

  // Final review B Minor 8: the area is keyed by the person, so nothing the previous person typed or opened stays on screen.
  it("An_account_found_in_place_of_another_starts_the_pages_afresh", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm/customers", { stores: [harbor, bay], extra: <Refresh /> });
    const search = await screen.findByRole("searchbox", { name: "Find a customer" });
    await user.type(search, "Jordan");
    expect(search).toHaveValue("Jordan");
    app.account.state.userId = "00000000-0000-4000-8000-0000000000b2";
    await user.click(screen.getByRole("button", { name: "Test: read who I am again" }));
    await waitFor(() => {
      expect(screen.getByRole("searchbox", { name: "Find a customer" })).toHaveValue("");
    });
    await appSettled();
  });
});
