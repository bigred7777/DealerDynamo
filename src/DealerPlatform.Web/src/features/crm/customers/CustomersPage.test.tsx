import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaOptions } from "../../../test/crmArea";
import { crmStore, crmStoreIds, exampleStore } from "../../../test/fixtures/crm";
import { customer360, customerIdOf, emailPoint, phonePoint, type Customer360 } from "../../../test/fixtures/crmCustomers";
import { appSettled } from "../../../test/settled";

const help = "Search by a full email address, a full phone number, or the first letters of a last name or company name (at least 2).";
const noMatch = "No customers match. Check the spelling, or search by a full email address or phone number.";
const readOnly = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read"] });

/** `count` customers with made-up names, ids 1..count. */
const many = (count: number): Customer360[] => Array.from({ length: count }, (_, i) => customer360(i + 1, { lastName: `Sample${String(i + 1).padStart(2, "0")}` }));

async function openCustomers(customers: Customer360[], options: CrmAreaOptions = {}) {
  const app = renderCrmArea("/crm/customers", { ...options, crm: { ...options.crm, customers } });
  expect(await screen.findByRole("heading", { level: 1, name: "Customers" })).toBeInTheDocument();
  return app;
}

const table = () => screen.getByRole("table", { name: "Customers" });
const bodyRows = () => within(table()).getAllByRole("row").slice(1);
const searchBox = () => screen.getByRole("searchbox", { name: "Find a customer" });

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

describe("CustomersPage", () => {
  it("Loading_shows_a_status", async () => {
    const app = renderCrmArea("/crm/customers", { crm: { customers: many(2) } });
    const held = app.crm.hold("GET", "/api/customers");
    await held.arrived;
    expect(await screen.findByRole("heading", { level: 1, name: "Customers" })).toBeInTheDocument();
    expect(screen.getByRole("status", { name: "Loading customers" })).toBeInTheDocument();
    await axe(document.body).then((result) => {
      expect(result).toHaveNoViolations();
    });
    held.release();
    expect(await screen.findByRole("table", { name: "Customers" })).toBeInTheDocument();
  });

  it("Failed_says_so_and_Try_again_reads_again", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm/customers", { crm: { customers: many(2) } });
    app.crm.state.customers.failing["GET /api/customers"] = { status: 500, slug: "server-error", title: "Server error.", times: 3 };
    expect(await screen.findByRole("heading", { level: 2, name: "Customers could not be loaded" })).toBeInTheDocument();
    expect(screen.getByRole("alert")).toHaveTextContent("Something went wrong on our side. Try again in a few minutes.");
    await noAxeViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("table", { name: "Customers" })).toBeInTheDocument();
  });

  it("Everyone_is_listed_before_any_search_with_the_search_explained", async () => {
    const app = await openCustomers(many(3));
    await screen.findByRole("table", { name: "Customers" });
    expect(bodyRows()).toHaveLength(3);
    expect(screen.getByRole("search", { name: "Find a customer" })).toBeInTheDocument();
    expect(searchBox()).toHaveAccessibleDescription(help);
    expect(screen.getByText("Customers are shared by every store of your dealership.")).toBeInTheDocument();
    // The list has no times: no time-zone line.
    expect(screen.queryByText(/time zone/)).not.toBeInTheDocument();
    const read = app.crm.customerRequests.filter((r) => r.method === "GET");
    expect(read).toHaveLength(1);
    expect(read[0]?.query).toEqual({ page: "1", pageSize: "25" });
    await noAxeViolations();
  });

  it("An_empty_dealership_says_so_and_offers_New_customer", async () => {
    await openCustomers([]);
    expect(await screen.findByText("No customers yet.")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(screen.getAllByRole("link", { name: "New customer" })[0]).toHaveAttribute("href", "/crm/customers/new");
    await noAxeViolations();
  });

  it("No_match_says_how_to_search", async () => {
    const user = userEvent.setup();
    await openCustomers(many(3));
    await screen.findByRole("table", { name: "Customers" });
    await user.type(searchBox(), "Nobody");
    await user.click(screen.getByRole("button", { name: "Search" }));
    expect(await screen.findByText(noMatch)).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    await noAxeViolations();
    // Show everyone brings the whole list back and empties the box.
    await user.click(screen.getByRole("button", { name: "Show everyone" }));
    await waitFor(() => {
      expect(bodyRows()).toHaveLength(3);
    });
    expect(searchBox()).toHaveValue("");
  });

  it("A_search_finds_by_last_name_email_or_phone_and_says_how_many", async () => {
    const user = userEvent.setup();
    const app = await openCustomers([
      customer360(1),
      customer360(2, { emails: [emailPoint(2, { address: "casey.placeholder@example.com" })] }),
      customer360(3, { phones: [phonePoint(3, { number: "+15550100077" })] }),
    ]);
    await screen.findByRole("table", { name: "Customers" });
    await user.type(searchBox(), "Sam");
    await user.click(screen.getByRole("button", { name: "Search" }));
    await waitFor(() => {
      expect(bodyRows()).toHaveLength(1);
    });
    expect(table()).toHaveTextContent("Jordan Sample");
    expect(screen.getByText("1 customer matches.")).toBeInTheDocument();
    await user.clear(searchBox());
    await user.type(searchBox(), "Casey.Placeholder@example.com{Enter}");
    await waitFor(() => {
      expect(table()).toHaveTextContent("Casey Placeholder");
    });
    await user.clear(searchBox());
    await user.type(searchBox(), "(555) 010-0077{Enter}");
    await waitFor(() => {
      expect(table()).toHaveTextContent("Riley Example");
    });
    expect(bodyRows()).toHaveLength(1);
    // Typing alone reads nothing: only Search does.
    const before = app.crm.customerRequests.length;
    await user.type(searchBox(), "x");
    await appSettled();
    expect(app.crm.customerRequests.length).toBe(before);
  });

  it("Rows_show_name_email_phone_and_the_duplicate_mark", async () => {
    await openCustomers([
      customer360(1, { possibleDuplicate: true }),
      customer360(2, { type: "Business", companyName: "Harbor Fleet Example LLC", firstName: "Casey", lastName: "Placeholder", emails: [], phones: [] }),
    ]);
    await screen.findByRole("table", { name: "Customers" });
    const [business, person] = bodyRows();
    // Sorted as the server sorts: by last name or company.
    expect(within(person as HTMLElement).getByRole("rowheader")).toHaveTextContent("Jordan Sample");
    expect(person).toHaveTextContent("Possible duplicate");
    expect(person).toHaveTextContent("customer1@example.com");
    expect(person).toHaveTextContent("(555) 010-0001");
    expect(within(business as HTMLElement).getByRole("rowheader")).toHaveTextContent("Harbor Fleet Example LLC");
    expect(business).not.toHaveTextContent("Possible duplicate");
    expect(business).toHaveTextContent("None");
    await noAxeViolations();
  });

  it("A_nameless_customer_reads_Customer_with_no_name", async () => {
    await openCustomers([customer360(1, { firstName: null, lastName: "  " })]);
    await screen.findByRole("table", { name: "Customers" });
    expect(within(table()).getByRole("link", { name: "Customer with no name" })).toBeInTheDocument();
  });

  it("Rows_link_by_id_only", async () => {
    await openCustomers(many(3));
    await screen.findByRole("table", { name: "Customers" });
    const links = within(table()).getAllByRole("link");
    expect(links.map((link) => link.getAttribute("href"))).toEqual([1, 2, 3].map((n) => `/crm/customers/${customerIdOf(n)}`));
  });

  it("Paging_reads_the_next_page_and_keeps_the_rows_while_it_loads", async () => {
    const user = userEvent.setup();
    const app = await openCustomers(many(30));
    await screen.findByRole("table", { name: "Customers" });
    expect(bodyRows()).toHaveLength(25);
    const pager = screen.getByRole("navigation", { name: "Customer pages" });
    expect(within(pager).getByRole("status")).toHaveTextContent("Showing 1 to 25 of 30");
    const held = app.crm.hold("GET", "/api/customers");
    await user.click(within(pager).getByRole("button", { name: "Next" }));
    await held.arrived;
    // The first page stays while the second loads; the pager says it is busy.
    expect(bodyRows()).toHaveLength(25);
    expect(within(pager).getByRole("button", { name: "Previous" })).toHaveAttribute("aria-disabled", "true");
    held.release();
    await waitFor(() => {
      expect(bodyRows()).toHaveLength(5);
    });
    expect(within(pager).getByRole("status")).toHaveTextContent("Showing 26 to 30 of 30");
    expect(app.crm.customerRequests.at(-1)?.query).toEqual({ page: "2", pageSize: "25" });
    expect(app.location()).toBe("/crm/customers");
    await noAxeViolations();
  });

  it("The_list_says_its_order", async () => {
    await openCustomers(many(3));
    await screen.findByRole("table", { name: "Customers" });
    expect(screen.getByText("Listed by last name. A business with a contact person is listed by that person's last name.")).toBeInTheDocument();
  });

  it("A_new_search_shows_no_old_rows_or_count_while_it_loads", async () => {
    const user = userEvent.setup();
    const app = await openCustomers(many(30));
    await screen.findByRole("table", { name: "Customers" });
    await user.type(searchBox(), "Sample0{Enter}");
    expect(await screen.findByText("9 customers match.")).toBeInTheDocument();
    const held = app.crm.hold("GET", "/api/customers");
    await user.clear(searchBox());
    await user.type(searchBox(), "Sample1{Enter}");
    await held.arrived;
    expect(screen.queryByRole("table", { name: "Customers" })).not.toBeInTheDocument();
    expect(screen.queryByText(/customers? match/)).not.toBeInTheDocument();
    expect(screen.getByRole("status", { name: "Loading customers" })).toBeInTheDocument();
    held.release();
    expect(await screen.findByText("10 customers match.")).toBeInTheDocument();
    expect(bodyRows()).toHaveLength(10);
  });

  it("One_letter_is_refused_without_a_request", async () => {
    const user = userEvent.setup();
    const app = await openCustomers(many(2));
    await screen.findByRole("table", { name: "Customers" });
    const before = app.crm.customerRequests.length;
    await user.type(searchBox(), " S {Enter}");
    expect(await screen.findByText("Type at least 2 letters, a full email address or a full phone number.")).toBeInTheDocument();
    expect(searchBox()).toHaveAttribute("aria-invalid", "true");
    expect(searchBox()).toHaveFocus();
    expect(app.crm.customerRequests.length).toBe(before);
    await noAxeViolations();
  });

  it("A_server_refusal_of_the_search_shows_under_the_field", async () => {
    const user = userEvent.setup();
    const app = await openCustomers(many(2));
    await screen.findByRole("table", { name: "Customers" });
    app.crm.state.customers.failing["GET /api/customers"] = {
      status: 400,
      slug: "validation-failed",
      title: "The request is not valid.",
      times: 1,
      extra: { errors: { q: "Search for an email, a phone number, or at least 2 characters of a last or company name." } },
    };
    await user.type(searchBox(), "@@{Enter}");
    expect(await screen.findByText("Type at least 2 letters, a full email address or a full phone number.")).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Customers could not be loaded" })).not.toBeInTheDocument();
  });

  it("The_search_text_never_appears_in_the_address_storage_history_or_title", async () => {
    const user = userEvent.setup();
    const calls = (["log", "info", "warn", "error", "debug"] as const).map((name) => vi.spyOn(console, name));
    const app = await openCustomers(many(30));
    await screen.findByRole("table", { name: "Customers" });
    await user.type(searchBox(), "Sample{Enter}");
    await waitFor(() => {
      expect(screen.getByText("30 customers match.")).toBeInTheDocument();
    });
    await user.click(within(screen.getByRole("navigation", { name: "Customer pages" })).getByRole("button", { name: "Next" }));
    await waitFor(() => {
      expect(bodyRows()).toHaveLength(5);
    });
    await user.click(within(table()).getAllByRole("link")[0] as HTMLElement);
    await screen.findByRole("heading", { level: 1, name: "Casey Sample26" });
    const said = [
      ...app.locations,
      ...app.states.map((state) => JSON.stringify(state ?? null)),
      document.title,
      ...Array.from({ length: sessionStorage.length }, (_, i) => `${sessionStorage.key(i) ?? ""}=${sessionStorage.getItem(sessionStorage.key(i) ?? "") ?? ""}`),
      ...Array.from({ length: localStorage.length }, (_, i) => `${localStorage.key(i) ?? ""}=${localStorage.getItem(localStorage.key(i) ?? "") ?? ""}`),
      ...calls.flatMap((spy) => spy.mock.calls.flat().map((arg) => String(arg))),
    ];
    expect(said.filter((text) => /Sample/i.test(text))).toEqual([]);
    expect(app.locations.every((location) => !location.includes("?"))).toBe(true);
  });

  it("The_search_and_page_are_kept_on_Back_from_a_customer", async () => {
    const user = userEvent.setup();
    await openCustomers(many(30));
    await screen.findByRole("table", { name: "Customers" });
    await user.type(searchBox(), "Sample{Enter}");
    await waitFor(() => {
      expect(screen.getByText("30 customers match.")).toBeInTheDocument();
    });
    await user.click(within(screen.getByRole("navigation", { name: "Customer pages" })).getByRole("button", { name: "Next" }));
    await waitFor(() => {
      expect(bodyRows()).toHaveLength(5);
    });
    await user.click(within(table()).getAllByRole("link")[0] as HTMLElement);
    await screen.findByRole("heading", { level: 1, name: "Casey Sample26" });
    await user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Customers" }));
    await screen.findByRole("heading", { level: 1, name: "Customers" });
    expect(searchBox()).toHaveValue("Sample");
    await waitFor(() => {
      expect(bodyRows()).toHaveLength(5);
    });
  });

  it("New_customer_needs_customer_write_somewhere", async () => {
    await openCustomers(many(1), { stores: [readOnly] });
    await screen.findByRole("table", { name: "Customers" });
    expect(screen.queryByRole("link", { name: "New customer" })).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("New_customer_shows_for_write_at_a_store_other_than_the_selected_one", async () => {
    const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", permissions: ["customer.read"] });
    const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", permissions: ["customer.read", "customer.write"] });
    await openCustomers(many(1), { stores: [harbor, bay] });
    await screen.findByRole("table", { name: "Customers" });
    expect(screen.getByRole("link", { name: "New customer" })).toHaveAttribute("href", "/crm/customers/new");
  });

  it("The_store_selector_does_not_change_the_list", async () => {
    const user = userEvent.setup();
    const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" });
    const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
    const app = await openCustomers(many(3), { stores: [harbor, bay] });
    await screen.findByRole("table", { name: "Customers" });
    const reads = app.crm.customerRequests.length;
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    await appSettled();
    expect(app.crm.customerRequests.length).toBe(reads);
    expect(bodyRows()).toHaveLength(3);
  });

  // Task 15 review I2: a kept page that is now past the end.
  it("A_kept_page_past_the_end_moves_back_to_the_last_page", async () => {
    const user = userEvent.setup();
    const app = await openCustomers(many(26));
    await screen.findByRole("table", { name: "Customers" });
    await user.click(within(screen.getByRole("navigation", { name: "Customer pages" })).getByRole("button", { name: "Next" }));
    await waitFor(() => {
      expect(bodyRows()).toHaveLength(1);
    });
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    app.crm.state.customers.customers.splice(0, 1);
    await user.click(within(menu()).getByRole("link", { name: "Customers" }));
    await screen.findByRole("heading", { level: 1, name: "Customers" });
    await waitFor(() => {
      expect(bodyRows()).toHaveLength(25);
    });
    expect(app.crm.customerRequests.filter((r) => r.method === "GET" && r.path === "/api/customers").map((r) => r.query["page"]).slice(-2)).toEqual(["2", "1"]);
  });
});
