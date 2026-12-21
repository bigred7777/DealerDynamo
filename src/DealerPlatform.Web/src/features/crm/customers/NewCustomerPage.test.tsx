import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { BackButton } from "../../../test/BackButton";
import { renderCrmArea, type CrmAreaOptions } from "../../../test/crmArea";
import { crmStore, crmStoreIds } from "../../../test/fixtures/crm";
import { customerIdOf } from "../../../test/fixtures/crmCustomers";
import { appSettled } from "../../../test/settled";
import { crmWords } from "../crmWords";

const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" });
const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
const office = crmStore({ rooftopId: crmStoreIds.office, name: "Harbor Office", roles: ["Office"], permissions: ["customer.read"] });
const created = customerIdOf(9000);

async function openForm(options: CrmAreaOptions = {}) {
  const app = renderCrmArea("/crm/customers/new", { stores: [harbor], ...options });
  expect(await screen.findByRole("heading", { level: 1, name: "New customer" })).toBeInTheDocument();
  return app;
}

const group = (name: string) => screen.getByRole("group", { name });
const save = () => screen.getByRole("button", { name: "Create customer" });

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

describe("NewCustomerPage", () => {
  it("Creates_a_person_and_opens_their_page_in_place_of_the_form", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm/customers", { stores: [harbor], extra: <BackButton /> });
    await user.click(await screen.findByRole("link", { name: "New customer" }));
    expect(await screen.findByRole("heading", { level: 1, name: "New customer" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Search first" })).toHaveAttribute("href", "/crm/customers");
    await noAxeViolations();
    await user.type(screen.getByRole("textbox", { name: "First name" }), " Jordan ");
    await user.type(screen.getByRole("textbox", { name: "Last name" }), "Sample");
    const email = within(group("Email address 1"));
    await user.type(email.getByRole("textbox", { name: "Address" }), "jordan.sample@example.com");
    await user.selectOptions(email.getByRole("combobox", { name: "Label" }), "Work");
    await user.click(screen.getByRole("button", { name: "Add a phone number" }));
    // The first phone row is left blank (not sent); the second is the number.
    const phone = within(group("Phone number 2"));
    await user.type(phone.getByRole("textbox", { name: "Number" }), "(555) 010-0042");
    await user.click(phone.getByRole("radio", { name: "Primary" }));
    await user.click(save());
    await screen.findByRole("heading", { level: 1, name: "Jordan Sample" });
    expect(app.location()).toBe(`/crm/customers/${created}`);
    const post = app.crm.customerRequests.find((r) => r.method === "POST");
    expect(post?.body).toEqual({
      type: "Individual",
      firstName: "Jordan",
      lastName: "Sample",
      companyName: null,
      emails: [{ address: "jordan.sample@example.com", label: "Work", isPrimary: true }],
      phones: [{ number: "(555) 010-0042", label: "Mobile", isPrimary: true }],
      primaryRooftopId: crmStoreIds.harbor,
    });
    // In place of the form: Back goes to the list, not to the filled form.
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await waitFor(() => {
      expect(app.location()).toBe("/crm/customers");
    });
  });

  it("A_business_needs_a_company_name_and_sends_its_contact", async () => {
    const user = userEvent.setup();
    const app = await openForm();
    await user.click(screen.getByRole("radio", { name: "A business" }));
    await user.type(screen.getByRole("textbox", { name: "Contact first name" }), "Casey");
    await user.click(save());
    const company = screen.getByRole("textbox", { name: /Company name/ });
    expect(await screen.findByText("Enter the company name.")).toBeInTheDocument();
    expect(company).toHaveAttribute("aria-invalid", "true");
    expect(company).toHaveFocus();
    expect(app.crm.customerRequests.filter((r) => r.method === "POST")).toHaveLength(0);
    await noAxeViolations();
    await user.type(company, "Harbor Fleet Example LLC");
    await user.click(save());
    await screen.findByRole("heading", { level: 1, name: "Harbor Fleet Example LLC" });
    expect(app.crm.customerRequests.find((r) => r.method === "POST")?.body).toMatchObject({
      type: "Business",
      companyName: "Harbor Fleet Example LLC",
      firstName: "Casey",
      lastName: null,
      emails: [],
      phones: [],
    });
  });

  it("A_person_needs_a_first_or_last_name", async () => {
    const user = userEvent.setup();
    const app = await openForm();
    await user.click(save());
    expect(await screen.findByText("Enter a first or last name.")).toBeInTheDocument();
    expect(screen.getByRole("textbox", { name: "Last name" })).toHaveAttribute("aria-invalid", "true");
    expect(app.crm.customerRequests).toHaveLength(0);
  });

  it("Client_checks_email_phone_length_and_repeats", async () => {
    const user = userEvent.setup();
    const app = await openForm();
    await user.type(screen.getByRole("textbox", { name: "Last name" }), "x".repeat(101));
    await user.type(within(group("Email address 1")).getByRole("textbox", { name: "Address" }), "jordan.example.com");
    await user.click(screen.getByRole("button", { name: "Add an email address" }));
    await user.click(screen.getByRole("button", { name: "Add an email address" }));
    await user.type(within(group("Email address 2")).getByRole("textbox", { name: "Address" }), "Casey@Example.com");
    await user.type(within(group("Email address 3")).getByRole("textbox", { name: "Address" }), "casey@example.com ");
    await user.type(within(group("Phone number 1")).getByRole("textbox", { name: "Number" }), "555-0100");
    await user.click(save());
    expect(await screen.findByText("At most 100 characters.")).toBeInTheDocument();
    expect(within(group("Email address 1")).getByText("Enter a whole email address.")).toBeInTheDocument();
    expect(within(group("Email address 2")).queryByText("Listed more than once.")).not.toBeInTheDocument();
    expect(within(group("Email address 3")).getByText("Listed more than once.")).toBeInTheDocument();
    expect(within(group("Phone number 1")).getByText("Enter a phone number with its area code.")).toBeInTheDocument();
    expect(app.crm.customerRequests).toHaveLength(0);
    await noAxeViolations();
  });

  it("Server_field_errors_land_on_the_right_row", async () => {
    const user = userEvent.setup();
    const app = await openForm();
    await user.type(screen.getByRole("textbox", { name: "Last name" }), "Sample");
    await user.click(screen.getByRole("button", { name: "Add a phone number" }));
    await user.click(screen.getByRole("button", { name: "Add a phone number" }));
    // Row 1 blank (not sent), row 2 fine, row 3 a number the form cannot judge but the server refuses (too short for a UK number):
    // the server's phones[1] is form row 3.
    await user.type(within(group("Phone number 2")).getByRole("textbox", { name: "Number" }), "(555) 010-0042");
    await user.type(within(group("Phone number 3")).getByRole("textbox", { name: "Number" }), "+44 20 7946 095");
    await user.click(save());
    const third = within(group("Phone number 3"));
    expect(await third.findByText("Check this number: no phone can have it.")).toBeInTheDocument();
    expect(third.getByRole("textbox", { name: "Number" })).toHaveFocus();
    expect(within(group("Phone number 2")).queryByText(/Check this number/)).not.toBeInTheDocument();
    expect((app.crm.customerRequests.at(-1)?.body as { phones: unknown[] }).phones).toHaveLength(2);
    await noAxeViolations();
  });

  it("Only_one_primary_of_each", async () => {
    const user = userEvent.setup();
    const app = await openForm();
    await user.type(screen.getByRole("textbox", { name: "Last name" }), "Sample");
    await user.click(screen.getByRole("button", { name: "Add an email address" }));
    await user.type(within(group("Email address 1")).getByRole("textbox", { name: "Address" }), "one@example.com");
    await user.type(within(group("Email address 2")).getByRole("textbox", { name: "Address" }), "two@example.com");
    expect(within(group("Email address 1")).getByRole("radio", { name: "Primary" })).toBeChecked();
    await user.click(within(group("Email address 2")).getByRole("radio", { name: "Primary" }));
    expect(within(group("Email address 1")).getByRole("radio", { name: "Primary" })).not.toBeChecked();
    await user.click(save());
    await screen.findByRole("heading", { level: 1, name: "Sample" });
    expect(app.crm.customerRequests.find((r) => r.method === "POST")?.body).toMatchObject({
      emails: [
        { address: "one@example.com", isPrimary: false },
        { address: "two@example.com", isPrimary: true },
      ],
    });
  });

  it("Removing_a_row_keeps_the_others", async () => {
    const user = userEvent.setup();
    await openForm();
    await user.click(screen.getByRole("button", { name: "Add an email address" }));
    await user.type(within(group("Email address 2")).getByRole("textbox", { name: "Address" }), "two@example.com");
    await user.click(within(group("Email address 1")).getByRole("button", { name: "Remove" }));
    expect(within(group("Email address 1")).getByRole("textbox", { name: "Address" })).toHaveValue("two@example.com");
    expect(screen.queryByRole("group", { name: "Email address 2" })).not.toBeInTheDocument();
  });

  it("Primary_store_offers_only_stores_with_customer_write_and_starts_on_the_selected_one", async () => {
    const user = userEvent.setup();
    const app = await openForm({ stores: [harbor, bay, office] });
    const select = screen.getByRole("combobox", { name: /Primary store/ });
    const options = within(select).getAllByRole("option").map((option) => option.textContent);
    expect(options).toEqual(["Bay Motors", "Harbor Motors"]);
    // The selected store is the first by name, Bay Motors, which allows it.
    expect(select).toHaveValue(crmStoreIds.bay);
    await user.selectOptions(select, "Harbor Motors");
    await user.type(screen.getByRole("textbox", { name: "Last name" }), "Sample");
    await user.click(save());
    await screen.findByRole("heading", { level: 1, name: "Sample" });
    expect(app.crm.customerRequests.find((r) => r.method === "POST")?.body).toMatchObject({ primaryRooftopId: crmStoreIds.harbor });
  });

  it("One_store_shows_its_name_in_place_of_a_choice", async () => {
    await openForm();
    expect(screen.queryByRole("combobox", { name: /Primary store/ })).not.toBeInTheDocument();
    expect(screen.getByText("Harbor Motors")).toBeInTheDocument();
  });

  it.each([
    { status: 403, slug: "forbidden", words: "You no longer have access to this." },
    { status: 404, slug: "not-found", words: "You can no longer add customers at that store. Choose another store." },
    { status: 409, slug: "conflict", words: "This customer was not saved because something changed at the same time. Try again." },
    { status: 503, slug: "service-unavailable", words: crmWords.problems.busy },
    { status: 429, slug: "too-many-requests", words: "Refused." },
  ])("A $status refusal says so and keeps what was typed", async ({ status, slug, words }) => {
    const user = userEvent.setup();
    const app = await openForm();
    app.crm.state.customers.failing["POST /api/customers"] = { status, slug, title: "Refused.", times: 1 };
    await user.type(screen.getByRole("textbox", { name: "Last name" }), "Sample");
    await user.click(save());
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("The customer was not saved.");
    expect(alert).toHaveTextContent(words);
    expect(screen.getByRole("textbox", { name: "Last name" })).toHaveValue("Sample");
    expect(app.location()).toBe("/crm/customers/new");
    if (status === 403 || status === 404) {
      await waitFor(() => {
        expect(app.account.requests.filter((r) => r.path === "/api/me").length).toBeGreaterThanOrEqual(2);
      });
    }
    await noAxeViolations();
  });

  // Task 13 review I3: no answer, or any 5xx but the API's own "unavailable", may have made the customer.
  it.each([
    { what: "500 server-error", failure: { status: 500, slug: "server-error", title: "x", times: 1 } },
    { what: "502 from a proxy", failure: { status: 502, slug: "bad-gateway", title: "x", times: 1 } },
    { what: "504 from a proxy", failure: { status: 504, slug: "gateway-timeout", title: "x", times: 1 } },
    { what: "no answer", failure: { status: 0, slug: "", title: "", times: 1, network: true } },
  ])("An unclear outcome says we could not tell and points to the search: $what", async ({ failure }) => {
    const user = userEvent.setup();
    const app = await openForm();
    app.crm.state.customers.failing["POST /api/customers"] = failure;
    await user.type(screen.getByRole("textbox", { name: "Last name" }), "Sample");
    await user.click(save());
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether the customer was saved.");
    expect(alert).toHaveTextContent("Search for the customer before you try again, so they are not added twice.");
    expect(alert).not.toHaveTextContent("was not saved");
    expect(screen.getByRole("textbox", { name: "Last name" })).toHaveValue("Sample");
    expect(app.location()).toBe("/crm/customers/new");
    await noAxeViolations();
  });

  it("A_store_taken_away_after_a_refusal_is_not_sent_again", async () => {
    const user = userEvent.setup();
    const app = await openForm({ stores: [harbor, bay] });
    await user.selectOptions(screen.getByRole("combobox", { name: /Primary store/ }), "Harbor Motors");
    await user.type(screen.getByRole("textbox", { name: "Last name" }), "Sample");
    // The person lost customer.write at Harbor Motors a moment ago: the server answers 404 and /api/me no longer lists it.
    app.setStores([bay]);
    app.crm.state.customers.failing["POST /api/customers"] = { status: 404, slug: "not-found", title: "The rooftop was not found.", times: 1 };
    await user.click(save());
    expect(await screen.findByRole("alert")).toHaveTextContent("The customer was not saved.");
    await waitFor(() => {
      expect(screen.queryByRole("combobox", { name: /Primary store/ })).not.toBeInTheDocument();
    });
    expect(screen.getByText("Bay Motors")).toBeInTheDocument();
    await user.click(save());
    await screen.findByRole("heading", { level: 1, name: "Sample" });
    expect(app.crm.customerRequests.filter((r) => r.method === "POST").at(-1)?.body).toMatchObject({ primaryRooftopId: crmStoreIds.bay });
  });

  it("A_number_the_server_finds_listed_twice_says_so", async () => {
    const user = userEvent.setup();
    const app = await openForm();
    await user.type(screen.getByRole("textbox", { name: "Last name" }), "Sample");
    await user.type(within(group("Phone number 1")).getByRole("textbox", { name: "Number" }), "(555) 010-0042");
    app.crm.state.customers.failing["POST /api/customers"] = {
      status: 400,
      slug: "validation-failed",
      title: "The request is not valid.",
      times: 1,
      extra: { errors: { "phones[0].number": ["Listed more than once."] } },
    };
    await user.click(save());
    const row = within(group("Phone number 1"));
    expect(await row.findByText("Listed more than once.")).toBeInTheDocument();
    expect(row.queryByText(/no phone can have it/)).not.toBeInTheDocument();
  });

  it("A_customer_read_only_person_gets_not_found", async () => {
    const app = renderCrmArea("/crm/customers/new", { stores: [office] });
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(app.crm.customerRequests).toHaveLength(0);
  });
});
