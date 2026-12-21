import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { BackButton } from "../../../test/BackButton";
import { renderCrmArea, type CrmAreaOptions } from "../../../test/crmArea";
import { crmStore, crmStoreIds, exampleStore } from "../../../test/fixtures/crm";
import { customer360, phonePoint } from "../../../test/fixtures/crmCustomers";
import { listedLead, type LeadSourceOption } from "../../../test/fixtures/crmLeads";
import { appSettled } from "../../../test/settled";

/**
 * New lead (design 5.2 screen 4, `/crm/leads/new`): a phone or walk-in lead entered by hand, created at a store where the person holds
 * lead.write. The server matches the customer by email or phone, finds a duplicate, and gives a lead routing assigns to nobody to the
 * person who entered it; the answer is only `{leadId, outcome}`, so the lead's page (which reads it) shows who has it. The clock reads
 * 10:00 AM Eastern on 18 Dec 2026.
 */
const sources: LeadSourceOption[] = [
  { id: "00000000-0000-4000-8000-00000000a501", name: "Example Cars Online", category: "Internet" },
  { id: "00000000-0000-4000-8000-00000000a502", name: "Phone-up", category: "Phone" },
];
const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" });
const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
const office = crmStore({ rooftopId: crmStoreIds.office, name: "Harbor Office", roles: ["Office"], permissions: ["customer.read", "lead.read"] });

async function openNewLead(options: CrmAreaOptions = {}, route = "/crm/leads/new") {
  const app = renderCrmArea(route, { ...options, crm: { ...options.crm, leads: { sources, ...options.crm?.leads } } });
  if (route === "/crm/leads/new") await screen.findByRole("heading", { level: 1, name: "New lead" });
  return app;
}

type App = Awaited<ReturnType<typeof openNewLead>>;
const creates = (app: App) => app.crm.leadRequests.filter((r) => r.operation === "createLead");
const form = () => screen.getByRole("form", { name: "New lead" });
const box = (name: string | RegExp) => within(form()).getByRole("textbox", { name });
/** The source: a text box with suggestions (a combobox). */
const sourceBox = () => within(form()).getByRole("combobox", { name: /^Source/ });
const save = () => within(form()).getByRole("button", { name: "Create the lead" });

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

async function fillLead(user: ReturnType<typeof userEvent.setup>, { source = "Phone-up", last = "Sample", phone = "(555) 010-0042" } = {}) {
  await user.type(sourceBox(), source);
  await user.type(box("Last name"), last);
  if (phone !== "") await user.type(box("Phone number"), phone);
}

describe("NewLeadPage", () => {
  it("Creates_a_lead_with_the_exact_body_and_opens_it_in_place_of_the_form", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm/leads", { extra: <BackButton />, crm: { leads: { sources } } });
    await user.click(await screen.findByRole("link", { name: "New lead" }));
    await screen.findByRole("heading", { level: 1, name: "New lead" });
    expect(document.title).toBe("New lead · DealerDynamo");
    await noAxeViolations();
    await fillLead(user);
    await user.type(box("First name"), "Jordan");
    await user.click(save());
    expect(await screen.findByRole("region", { name: "Lead" })).toBeInTheDocument();
    expect(creates(app)).toHaveLength(1);
    expect(creates(app)[0]?.body).toEqual({
      rooftopId: exampleStore.rooftopId,
      sourceName: "Phone-up",
      category: "Phone",
      type: "Sales",
      person: { firstName: "Jordan", lastName: "Sample", email: null, phone: "(555) 010-0042", postalCode: null },
      vehicle: null,
      tradeIn: null,
      comments: null,
      consent: null,
    });
    const created = app.crm.state.leads.leads[0];
    expect(app.location()).toBe(`/crm/leads/${created?.id ?? ""}`);
    expect(await screen.findAllByText("Lead created.")).not.toHaveLength(0);
    // The page reads the lead: a lead routing gave nobody went to the person who entered it.
    await waitFor(() => {
      expect(within(screen.getByRole("region", { name: "Lead" })).getByText("Assigned to").nextElementSibling).toHaveTextContent("Dana Example");
    });
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await screen.findByRole("heading", { level: 1, name: "Leads" });
    expect(app.location()).toBe("/crm/leads");
  });

  it("A_duplicate_opens_the_new_lead_and_says_it_was_marked_a_duplicate", async () => {
    const user = userEvent.setup();
    const customer = customer360(42, { phones: [phonePoint(42)] });
    const earlier = listedLead(1, { customerId: customer.id, status: "Working" });
    const app = await openNewLead({ crm: { customers: [customer], leads: { leads: [earlier] } } });
    await fillLead(user);
    await user.click(save());
    expect(await screen.findAllByText("This customer already had an open lead, so this one is marked as a duplicate.")).not.toHaveLength(0);
    const panel = await screen.findByRole("region", { name: "Lead" });
    expect(await within(panel).findByText("Duplicate of an earlier lead.")).toBeInTheDocument();
    expect(within(panel).getByRole("link", { name: "Open the earlier lead" })).toHaveAttribute("href", `/crm/leads/${earlier.id}`);
    expect(app.crm.state.leads.leads[0]?.status).toBe("Duplicate");
  });

  it("Needs_an_email_or_a_phone", async () => {
    const user = userEvent.setup();
    const app = await openNewLead();
    await fillLead(user, { phone: "" });
    await user.click(save());
    expect(await within(form()).findByText("Enter an email address or a phone number.")).toBeInTheDocument();
    expect(box("Email address")).toHaveFocus();
    expect(creates(app)).toHaveLength(0);
    await noAxeViolations();
  });

  it("Client_checks_lengths_email_phone_and_year_and_focuses_the_first", async () => {
    const user = userEvent.setup();
    const app = await openNewLead();
    await fillLead(user, { phone: "010-0042" });
    await user.type(box("Email address"), "jordan.sample");
    fireEvent.change(box("Make"), { target: { value: "x".repeat(101) } });
    await user.type(within(form()).getByRole("textbox", { name: "Year" }), "1800");
    await user.click(save());
    expect(await within(form()).findByText("Enter a whole email address.")).toBeInTheDocument();
    expect(within(form()).getByText("Enter a phone number with its area code.")).toBeInTheDocument();
    expect(within(form()).getByText(/^Enter a year from 1900 to 2027\./)).toBeInTheDocument();
    expect(within(form()).getByText("At most 100 characters.")).toBeInTheDocument();
    expect(box("Email address")).toHaveFocus();
    expect(creates(app)).toHaveLength(0);
    await noAxeViolations();
  });

  it("Consent_offers_texts_and_email_only_and_says_an_earlier_opt_out_stays", async () => {
    const user = userEvent.setup();
    await openNewLead();
    expect(within(form()).queryByRole("radio")).not.toBeInTheDocument();
    await user.click(within(form()).getByRole("checkbox", { name: "The customer agreed to be contacted" }));
    const channel = within(form()).getByRole("group", { name: "How they agreed to be contacted" });
    expect(within(channel).getAllByRole("radio").map((r) => r.getAttribute("value"))).toEqual(["Sms", "Email"]);
    expect(within(channel).getByRole("radio", { name: "Texts to the phone number" })).toBeChecked();
    expect(within(form()).queryByRole("radio", { name: /call/i })).not.toBeInTheDocument();
    expect(form()).toHaveTextContent(
      "People at your stores can then text them. If they had already agreed in writing, this replaces that agreement: automated and marketing texts to this number stop until they agree in writing again. Leave the box clear if they agreed before.",
    );
    expect(form()).toHaveTextContent("If they asked earlier not to be contacted this way, that stays: only the customer can change it.");
    await noAxeViolations();
  });

  it("Consent_fields_are_required_when_checked_and_send_the_chosen_point_and_the_clock_time", async () => {
    const user = userEvent.setup();
    const app = await openNewLead();
    await fillLead(user);
    await user.click(within(form()).getByRole("checkbox", { name: "The customer agreed to be contacted" }));
    await user.click(within(form()).getByRole("radio", { name: "Email to the email address" }));
    await user.click(save());
    expect(await within(form()).findByText("Enter the email address they agreed to get email at.")).toBeInTheDocument();
    expect(within(form()).getByText("Write down what you told the customer.")).toBeInTheDocument();
    expect(creates(app)).toHaveLength(0);
    await user.type(box("Email address"), "jordan.sample@example.com");
    await user.type(box(/^What you told the customer/), "We will email you about this car.");
    await user.click(save());
    await screen.findByRole("region", { name: "Lead" });
    expect(creates(app)[0]?.body).toMatchObject({
      person: { email: "jordan.sample@example.com", phone: "(555) 010-0042" },
      consent: { channel: "Email", contactPoint: "jordan.sample@example.com", textShown: "We will email you about this car.", capturedAt: "2026-12-18T15:00:00.000Z" },
    });
  });

  it("Field_errors_from_a_400_land_on_their_fields", async () => {
    const user = userEvent.setup();
    const app = await openNewLead({
      crm: {
        leads: {
          refuse: {
            createLead: {
              status: 400,
              slug: "validation-failed",
              extensions: { errors: { "person.email": ["Not a valid email address."], sourceName: ["Required, at most 100 characters."] } },
            },
          },
        },
      },
    });
    await fillLead(user);
    await user.type(box("Email address"), "jordan@example");
    await user.click(save());
    expect(await within(form()).findByText("Enter where the lead came from, in at most 100 characters.")).toBeInTheDocument();
    expect(within(form()).getByText("Enter a whole email address.")).toBeInTheDocument();
    expect(sourceBox()).toHaveFocus();
    expect(box("Email address")).toHaveValue("jordan@example");
    expect(creates(app)).toHaveLength(1);
    await noAxeViolations();
  });

  it("A_known_source_fixes_its_category_and_sources_are_offered", async () => {
    const user = userEvent.setup();
    const app = await openNewLead();
    const list = document.getElementById(sourceBox().getAttribute("list") ?? "");
    await waitFor(() => {
      expect(Array.from(list?.querySelectorAll("option") ?? []).map((o) => o.value)).toEqual(["Example Cars Online", "Phone-up"]);
    });
    expect(within(form()).getByRole("combobox", { name: /^Category/ })).toHaveValue("Phone");
    await fillLead(user, { source: "example cars online" });
    expect(within(form()).queryByRole("combobox", { name: /^Category/ })).not.toBeInTheDocument();
    expect(form()).toHaveTextContent("Internet (set for this source)");
    await user.click(save());
    await screen.findByRole("region", { name: "Lead" });
    expect(creates(app)[0]?.body).toMatchObject({ sourceName: "example cars online", category: "Internet" });
  });

  it("Sources_are_not_read_without_lead_read", async () => {
    const user = userEvent.setup();
    const writer = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read", "lead.write"] });
    const app = await openNewLead({ stores: [writer] });
    await fillLead(user, { source: "Harbor Fair" });
    await user.selectOptions(within(form()).getByRole("combobox", { name: /^Category/ }), "Event");
    await user.click(save());
    await waitFor(() => {
      expect(creates(app)).toHaveLength(1);
    });
    expect(app.crm.leadRequests.filter((r) => r.operation === "listLeadSources")).toHaveLength(0);
    expect(creates(app)[0]?.body).toMatchObject({ sourceName: "Harbor Fair", category: "Event" });
  });

  it("Store_offers_only_lead_write_stores_with_the_selected_one_first", async () => {
    const user = userEvent.setup();
    await openNewLead({ stores: [harbor, bay, office] }, "/crm/leads");
    await user.selectOptions(await screen.findByRole("combobox", { name: "Store" }), "Harbor Motors");
    await user.click(await screen.findByRole("link", { name: "New lead" }));
    await screen.findByRole("heading", { level: 1, name: "New lead" });
    const store = within(form()).getByRole("combobox", { name: /^Store/ });
    // The selected store first, then the others by name (Bay Motors would come first by name).
    expect(within(store).getAllByRole("option").map((o) => o.textContent)).toEqual(["Harbor Motors", "Bay Motors"]);
    expect(store).toHaveValue(crmStoreIds.harbor);
  });

  it("One_store_shows_its_name_in_place_of_a_choice", async () => {
    await openNewLead();
    expect(within(form()).queryByRole("combobox", { name: /^Store/ })).not.toBeInTheDocument();
    expect(form()).toHaveTextContent("Example Motors");
  });

  it.each([
    { status: 403, slug: "forbidden", says: "You no longer have access to this." },
    { status: 404, slug: "not-found", says: "You can no longer add leads at Example Motors." },
    { status: 503, slug: "service-unavailable", says: "DealerDynamo is busy. Try again in a minute." },
    { status: 429, slug: "too-many-requests", says: "Too many requests." },
  ])("A $status refusal says the lead was not created and keeps what was typed", async ({ status, slug, says }) => {
    const user = userEvent.setup();
    const app = await openNewLead({ crm: { leads: { refuse: { createLead: { status, slug, title: "Too many requests." } } } } });
    await fillLead(user);
    await user.click(save());
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("The lead was not created.");
    expect(alert).toHaveTextContent(says);
    expect(alert).not.toHaveTextContent("We could not tell");
    expect(box("Last name")).toHaveValue("Sample");
    expect(app.location()).toBe("/crm/leads/new");
    if (status === 403 || status === 404) {
      await waitFor(() => {
        expect(app.account.requests.filter((r) => r.path === "/api/me").length).toBeGreaterThanOrEqual(2);
      });
    }
    expect(app.crm.leadRequests.filter((r) => r.operation === "listLeads")).toHaveLength(0);
    await noAxeViolations();
  });

  it.each([
    { what: "500 server-error", failure: { status: 500, slug: "server-error" } },
    { what: "502 from a proxy", failure: { status: 502, slug: "bad-gateway" } },
    { what: "504 from a proxy", failure: { status: 504, slug: "gateway-timeout" } },
    { what: "no answer", failure: { status: 0, slug: "", network: true } },
  ])("An unclear outcome ($what) says we could not tell and shows the store's newest leads before a second save", async ({ failure }) => {
    const user = userEvent.setup();
    const app = await openNewLead({ crm: { leads: { failAfterCreate: failure } } });
    await fillLead(user);
    await user.click(save());
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether the lead was created.");
    expect(alert).toHaveTextContent("Check the store's newest leads below before you try again: saving again adds a second lead if the first was made.");
    expect(alert.parentElement).toHaveFocus();
    const check = await screen.findByRole("region", { name: "The newest leads at Example Motors" });
    expect(app.crm.leadRequests.find((r) => r.operation === "listLeads")?.query).toEqual({ rooftopId: exampleStore.rooftopId, page: "1", pageSize: "5" });
    // It was made: the check shows it, by its id only.
    const created = app.crm.state.leads.leads[0];
    expect(await within(check).findByRole("link", { name: "Sample" })).toHaveAttribute("href", `/crm/leads/${created?.id ?? ""}`);
    expect(box("Last name")).toHaveValue("Sample");
    expect(save()).toBeInTheDocument();
    expect(app.location()).toBe("/crm/leads/new");
    await noAxeViolations();
  });

  it("An_unclear_outcome_with_nothing_made_says_no_lead_has_arrived", async () => {
    const user = userEvent.setup();
    await openNewLead({ crm: { leads: { refuse: { createLead: { status: 500, slug: "server-error" } } } } });
    await fillLead(user);
    await user.click(save());
    const check = await screen.findByRole("region", { name: "The newest leads at Example Motors" });
    expect(await within(check).findByText("Example Motors has no leads yet.")).toBeInTheDocument();
  });

  // Task 14 review m2: a browser clock three minutes fast must not hide the lead the server just made (at 10:00 AM by its clock).
  it("The_check_after_an_unclear_outcome_lists_the_newest_leads_whatever_this_browser_s_clock_says", async () => {
    const user = userEvent.setup();
    const app = await openNewLead({ now: () => new Date("2026-12-18T15:03:00Z"), crm: { leads: { failAfterCreate: { status: 500, slug: "server-error" } } } });
    await fillLead(user);
    await user.click(save());
    const check = await screen.findByRole("region", { name: "The newest leads at Example Motors" });
    const created = app.crm.state.leads.leads[0];
    expect(await within(check).findByRole("link", { name: "Sample" })).toHaveAttribute("href", `/crm/leads/${created?.id ?? ""}`);
    expect(check).toHaveTextContent("18 Dec 2026, 10:00 AM");
    expect(app.crm.leadRequests.find((r) => r.operation === "listLeads")?.query).not.toHaveProperty("receivedFrom");
  });

  // Task 14 review m1: the list needs lead.read at the store; without it the other line shows and nothing is listed.
  it("An_unclear_outcome_without_lead_read_at_the_store_lists_nothing_and_says_to_check_the_store_s_leads", async () => {
    const user = userEvent.setup();
    const writer = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read", "lead.write"] });
    const app = await openNewLead({ stores: [writer], crm: { leads: { refuse: { createLead: { status: 500, slug: "server-error" } } } } });
    await fillLead(user);
    await user.click(save());
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether the lead was created.");
    expect(alert).toHaveTextContent("Check the store's leads before you try again: saving again adds a second lead if the first was made.");
    await appSettled();
    expect(screen.queryByRole("region", { name: /^The newest leads at / })).not.toBeInTheDocument();
    expect(app.crm.leadRequests.filter((r) => r.operation === "listLeads")).toHaveLength(0);
    await noAxeViolations();
  });

  it("Two_submits_in_one_moment_create_once", async () => {
    const user = userEvent.setup();
    const app = await openNewLead();
    await fillLead(user);
    // Enter in a field twice before the busy state has rendered: the second submit must not send again.
    act(() => {
      fireEvent.submit(form());
      fireEvent.submit(form());
    });
    await screen.findByRole("region", { name: "Lead" });
    expect(creates(app)).toHaveLength(1);
  });

  it("One_save_at_a_time", async () => {
    const user = userEvent.setup();
    const app = await openNewLead();
    await fillLead(user);
    const held = app.crm.hold("POST", "/api/leads");
    await user.dblClick(save());
    await held.arrived;
    expect(save()).toHaveAttribute("aria-disabled", "true");
    expect(save()).not.toBeDisabled();
    expect(save()).toHaveFocus();
    await user.click(save());
    held.release();
    await screen.findByRole("region", { name: "Lead" });
    expect(creates(app)).toHaveLength(1);
  });

  it("Typed_values_never_reach_the_console_storage_address_history_keys_or_announcements", async () => {
    const user = userEvent.setup();
    const calls = (["log", "info", "warn", "error", "debug"] as const).map((name) => vi.spyOn(console, name));
    const app = await openNewLead({ crm: { leads: { failAfterCreate: { status: 500, slug: "server-error" } } } });
    await fillLead(user, { last: "Placeholderton" });
    await user.type(box("Email address"), "casey.placeholderton@example.com");
    await user.type(box("Trade-in"), "Teal wagon 4417");
    await user.type(box(/^Comments/), "Prefers Tuesday 4418");
    await user.click(within(form()).getByRole("checkbox", { name: "The customer agreed to be contacted" }));
    await user.type(box(/^What you told the customer/), "Promised texts 4419");
    await user.click(save());
    await screen.findByRole("region", { name: "The newest leads at Example Motors" });
    // Then a second save that is answered.
    await user.click(save());
    await screen.findByRole("region", { name: "Lead" });
    const typed = /Placeholderton|4417|4418|4419|010-0042|5550100042/i;
    const said = [
      ...app.locations,
      ...app.states.map((state) => JSON.stringify(state ?? null)),
      document.title,
      ...Array.from({ length: sessionStorage.length }, (_, i) => `${sessionStorage.key(i) ?? ""}=${sessionStorage.getItem(sessionStorage.key(i) ?? "") ?? ""}`),
      ...Array.from({ length: localStorage.length }, (_, i) => `${localStorage.key(i) ?? ""}=${localStorage.getItem(localStorage.key(i) ?? "") ?? ""}`),
      ...calls.flatMap((spy) => spy.mock.calls.flat().map((arg) => String(arg))),
      JSON.stringify(app.queryClient.getQueryCache().getAll().map((q) => q.queryKey)),
      JSON.stringify(app.queryClient.getMutationCache().getAll().map((m) => m.state.variables)),
      ...screen.queryAllByRole("status").map((s) => s.textContent),
      ...Array.from(document.querySelectorAll("[aria-live]")).map((s) => s.textContent),
    ];
    expect(said.filter((text) => typed.test(text))).toEqual([]);
  });

  it("Without_lead_read_at_the_store_a_created_lead_clears_the_form_and_stays", async () => {
    const user = userEvent.setup();
    const writer = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read", "lead.write"] });
    const app = await openNewLead({ stores: [writer] });
    await fillLead(user);
    await user.click(save());
    expect(await screen.findAllByText("Lead created.")).not.toHaveLength(0);
    await waitFor(() => {
      expect(box("Last name")).toHaveValue("");
    });
    expect(screen.getByRole("heading", { level: 1, name: "New lead" })).toHaveFocus();
    expect(app.location()).toBe("/crm/leads/new");
    expect(app.crm.leadRequests.filter((r) => r.operation === "getLead")).toHaveLength(0);
  });
});
