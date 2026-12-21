import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaOptions } from "../../../test/crmArea";
import { fakeMe } from "../../../test/fakeAccount";
import { crmId, crmStore, crmStoreIds, exampleStore, salespersonCodes } from "../../../test/fixtures/crm";
import { consent, customer360, customerIdOf, emailPoint, phonePoint, type Customer360 } from "../../../test/fixtures/crmCustomers";
import { appSettled } from "../../../test/settled";
import { profilePatch, type ProfileValues } from "./customerProfilePatch";

const id = customerIdOf(1);
const readOnly = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read"] });
/** customer.write without lead.write (an office role that keeps customer records). */
const officeWriter = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read", "customer.write"] });

/** Phones: agreed to texts; asked not to get texts and not to be called; no answer. Emails: agreed and bounced; asked not to; no answer. */
const withConsents = (overrides: Partial<Customer360> = {}) =>
  customer360(1, {
    phones: [
      phonePoint(1, { consents: [consent("Sms", "OptIn")] }),
      phonePoint(2, { isPrimary: false, label: "Work", consents: [consent("Sms", "OptOut"), consent("Call", "OptOut")] }),
      phonePoint(3, { isPrimary: false, label: "Home", consents: [consent("Call", "OptIn")] }),
    ],
    emails: [
      emailPoint(1, { consents: [consent("Email", "OptIn")], undeliverableAt: "2026-12-10T15:00:00Z", undeliverableReason: "hard-bounce" }),
      emailPoint(2, { isPrimary: false, label: "Work", consents: [consent("Email", "OptOut")] }),
      emailPoint(3, { isPrimary: false, label: "Other" }),
    ],
    ...overrides,
  });

async function openDetails(customer: Customer360 = withConsents(), options: CrmAreaOptions = {}) {
  const app = renderCrmArea(`/crm/customers/${id}`, { ...options, crm: { ...options.crm, customers: [customer] } });
  // History is the tab shown on arrival (Task 11): open Details.
  await userEvent.click(await screen.findByRole("tab", { name: "Details" }));
  await appSettled();
  return app;
}

const section = (name: string) => screen.getByRole("heading", { level: 2, name }).closest("section") as HTMLElement;
const point = (text: string) => screen.getByText(text).closest("li") as HTMLElement;
const dialog = () => screen.getByRole("dialog");

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

describe("CustomerDetails", () => {
  it("Each_consent_state_reads_in_plain_words", async () => {
    await openDetails();
    const first = point("(555) 010-0001");
    expect(first).toHaveTextContent("Mobile");
    expect(first).toHaveTextContent("Primary");
    expect(first).toHaveTextContent("Agreed to texts on 12 Dec 2026");
    const second = point("(555) 010-0002");
    expect(second).toHaveTextContent("Asked not to get texts on 12 Dec 2026");
    expect(second).toHaveTextContent("Asked not to be called");
    expect(second).toHaveTextContent("Only the customer can start texts again, by texting START.");
    const third = point("(555) 010-0003");
    expect(third).toHaveTextContent("No answer about texts yet");
    // A call agreement is not shown: only a customer's "do not call" is.
    expect(third).not.toHaveTextContent(/call/i);
    expect(first).not.toHaveTextContent(/call/i);
    expect(point("customer1@example.com")).toHaveTextContent("Agreed to email on 12 Dec 2026");
    expect(point("customer1@example.com")).toHaveTextContent("Email bounced on 10 Dec 2026");
    expect(point("customer2@example.com")).toHaveTextContent("Asked not to get email on 12 Dec 2026");
    expect(point("customer2@example.com")).toHaveTextContent("Only the customer can start emails again.");
    expect(point("customer3@example.com")).toHaveTextContent("No answer about email yet");
    await noAxeViolations();
  });

  it("Dates_are_the_store_s_day_for_a_viewer_elsewhere", async () => {
    // 03:30 UTC on 13 Dec is still 12 Dec in Eastern Time.
    await openDetails(customer360(1, { phones: [phonePoint(1, { consents: [consent("Sms", "OptIn", "2026-12-13T03:30:00Z")] })] }), {
      viewerZone: "Europe/London",
    });
    expect(point("(555) 010-0001")).toHaveTextContent("Agreed to texts on 12 Dec 2026");
  });

  it("No_control_records_or_changes_call_consent", async () => {
    await openDetails();
    const second = point("(555) 010-0002");
    expect(within(second).queryAllByRole("button").map((b) => b.textContent)).toEqual(["Remove"]);
    expect(screen.queryByRole("button", { name: /call/i })).not.toBeInTheDocument();
  });

  it("An_opted_out_point_offers_no_way_to_opt_back_in", async () => {
    await openDetails();
    for (const text of ["(555) 010-0002", "customer2@example.com"]) {
      expect(within(point(text)).queryByRole("button", { name: "Record agreement" })).not.toBeInTheDocument();
      expect(within(point(text)).queryByRole("button", { name: "Asked to stop" })).not.toBeInTheDocument();
    }
    // Agreed already: only "Asked to stop". No answer: both.
    expect(within(point("(555) 010-0001")).queryByRole("button", { name: "Record agreement" })).not.toBeInTheDocument();
    expect(within(point("(555) 010-0001")).getByRole("button", { name: "Asked to stop" })).toBeInTheDocument();
    expect(within(point("(555) 010-0003")).getByRole("button", { name: "Record agreement" })).toBeInTheDocument();
    expect(within(point("(555) 010-0003")).getByRole("button", { name: "Asked to stop" })).toBeInTheDocument();
  });

  it("Record_agreement_sends_OptIn_and_shows_the_new_state", async () => {
    const user = userEvent.setup();
    const app = await openDetails();
    await user.click(within(point("(555) 010-0003")).getByRole("button", { name: "Record agreement" }));
    expect(within(dialog()).getByRole("heading", { name: "Record that they agreed to texts" })).toBeInTheDocument();
    expect(dialog()).toHaveTextContent(
      "The customer told you they agree to get texts at (555) 010-0003. People at your stores can then text them. Automated texts still need their written agreement.",
    );
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Record their agreement" }));
    await waitFor(() => {
      expect(point("(555) 010-0003")).toHaveTextContent("Agreed to texts on 18 Dec 2026");
    });
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(app.crm.customerRequests.find((r) => r.method === "POST")?.body).toEqual({ channel: "Sms", contactPoint: "+15550100003", status: "OptIn" });
  });

  it.each([
    { what: "the API's own 500", status: 500, slug: "server-error" },
    { what: "a 502 from a gateway", status: 502, slug: "bad-gateway" },
  ])("Record agreement with no clear outcome ($what) says we could not tell and reads the customer again", async ({ status, slug }) => {
    const user = userEvent.setup();
    const app = await openDetails();
    const customer = app.crm.state.customers.customers[0];
    if (customer === undefined) throw new Error("No customer.");
    app.crm.state.customers.failing[`POST /api/customers/${customer.id}/consents`] = { status, slug, title: "Failed.", times: 1 };
    const reads = app.crm.customerRequests.filter((r) => r.method === "GET").length;
    await user.click(within(point("(555) 010-0003")).getByRole("button", { name: "Record agreement" }));
    await user.click(within(dialog()).getByRole("button", { name: "Record their agreement" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether it was recorded.");
    expect(alert).not.toHaveTextContent("Nothing was recorded.");
    await waitFor(() => {
      expect(app.crm.customerRequests.filter((r) => r.method === "GET").length).toBeGreaterThan(reads);
    });
    await noAxeViolations();
  });

  it("Focus_after_Record_agreement_goes_to_the_point_s_remaining_action", async () => {
    const user = userEvent.setup();
    await openDetails();
    await user.click(within(point("(555) 010-0003")).getByRole("button", { name: "Record agreement" }));
    await user.click(within(dialog()).getByRole("button", { name: "Record their agreement" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    await waitFor(() => {
      expect(within(point("(555) 010-0003")).getByRole("button", { name: "Asked to stop" })).toHaveFocus();
    });
  });

  it("Focus_after_Asked_to_stop_goes_to_the_point_s_remaining_action", async () => {
    const user = userEvent.setup();
    await openDetails();
    await user.click(within(point("(555) 010-0001")).getByRole("button", { name: "Asked to stop" }));
    await user.click(within(dialog()).getByRole("button", { name: "Record that they asked to stop" }));
    await waitFor(() => {
      expect(within(point("(555) 010-0001")).getByRole("button", { name: "Remove" })).toHaveFocus();
    });
  });

  it("Focus_after_Remove_goes_to_the_section_s_Add_button", async () => {
    const user = userEvent.setup();
    await openDetails();
    await user.click(within(point("(555) 010-0003")).getByRole("button", { name: "Remove" }));
    await user.click(within(dialog()).getByRole("button", { name: "Remove" }));
    await waitFor(() => {
      expect(screen.queryByText("(555) 010-0003")).not.toBeInTheDocument();
    });
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Add a phone number" })).toHaveFocus();
    });
  });

  it("Focus_after_Clear_the_bounce_goes_to_the_point_s_remaining_action", async () => {
    const user = userEvent.setup();
    await openDetails();
    await user.click(within(point("customer1@example.com")).getByRole("button", { name: "Clear the bounce" }));
    await user.click(within(dialog()).getByRole("button", { name: "Clear the bounce" }));
    await waitFor(() => {
      expect(within(point("customer1@example.com")).getByRole("button", { name: "Asked to stop" })).toHaveFocus();
    });
  });

  it("Asked_to_stop_sends_OptOut_for_a_customer_write_person_without_lead_write", async () => {
    const user = userEvent.setup();
    const app = await openDetails(withConsents(), { stores: [officeWriter] });
    await user.click(within(point("customer3@example.com")).getByRole("button", { name: "Asked to stop" }));
    expect(within(dialog()).getByRole("heading", { name: "Record that they asked to stop email" })).toBeInTheDocument();
    expect(dialog()).toHaveTextContent("Email to this address stops at once, automated email too. Only the customer can start it again.");
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Record that they asked to stop" }));
    await waitFor(() => {
      expect(point("customer3@example.com")).toHaveTextContent("Asked not to get email on 18 Dec 2026");
    });
    expect(point("customer3@example.com")).toHaveTextContent("Only the customer can start emails again.");
    expect(app.crm.customerRequests.find((r) => r.method === "POST")?.body).toEqual({ channel: "Email", contactPoint: "customer3@example.com", status: "OptOut" });
  });

  it("An_opted_out_refusal_says_only_the_customer_can_restart_and_reads_again", async () => {
    const user = userEvent.setup();
    const app = await openDetails();
    // The customer texted STOP after the page was read.
    // Consent belongs to the number for the whole dealership, as the server keeps it.
    (app.crm.state.customers.consents ??= {})["Sms:+15550100003"] = consent("Sms", "OptOut", "2026-12-18T14:00:00Z");
    await user.click(within(point("(555) 010-0003")).getByRole("button", { name: "Record agreement" }));
    await user.click(within(dialog()).getByRole("button", { name: "Record their agreement" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("Only the customer can start texts again, by texting START.");
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Cancel" }));
    await waitFor(() => {
      expect(point("(555) 010-0003")).toHaveTextContent("Asked not to get texts on 18 Dec 2026");
    });
  });

  it("A_bounce_shows_and_Clear_the_bounce_clears_it_for_every_customer_with_the_address", async () => {
    const user = userEvent.setup();
    const app = await openDetails();
    await user.click(within(point("customer1@example.com")).getByRole("button", { name: "Clear the bounce" }));
    expect(dialog()).toHaveTextContent(
      "Only clear it when you know the address works now, for example after the customer fixed their mailbox. This clears it for every customer of your dealership with this address.",
    );
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Clear the bounce" }));
    await waitFor(() => {
      expect(point("customer1@example.com")).not.toHaveTextContent("Email bounced");
    });
    const sent = app.crm.customerRequests.find((r) => r.method === "DELETE");
    expect(sent?.path).toBe(`/api/customers/${id}/emails/${withConsents().emails[0]?.id ?? ""}/undeliverable`);
  });

  it("Add_and_remove_a_phone", async () => {
    const user = userEvent.setup();
    const app = await openDetails();
    await user.click(within(section("Phone numbers")).getByRole("button", { name: "Add a phone number" }));
    const add = within(dialog());
    await user.click(add.getByRole("button", { name: "Add" }));
    expect(await add.findByText("Enter a phone number with its area code.")).toBeInTheDocument();
    await noAxeViolations();
    await user.type(add.getByRole("textbox", { name: /Phone number/ }), "(555) 010-0055");
    await user.selectOptions(add.getByRole("combobox", { name: "Label" }), "Work");
    await user.click(add.getByRole("checkbox", { name: "Make this the primary phone number" }));
    await user.click(add.getByRole("button", { name: "Add" }));
    await waitFor(() => {
      expect(point("(555) 010-0055")).toHaveTextContent("Primary");
    });
    expect(app.crm.customerRequests.find((r) => r.method === "POST")?.body).toEqual({ number: "(555) 010-0055", label: "Work", isPrimary: true });
    expect(point("(555) 010-0001")).not.toHaveTextContent("Primary");

    await user.click(within(point("(555) 010-0055")).getByRole("button", { name: "Remove" }));
    expect(within(dialog()).getByRole("heading", { name: "Remove this phone number?" })).toBeInTheDocument();
    expect(dialog()).toHaveTextContent("(555) 010-0055 will no longer be listed for this customer. Another number becomes the primary.");
    await user.click(within(dialog()).getByRole("button", { name: "Remove" }));
    await waitFor(() => {
      expect(screen.queryByText("(555) 010-0055")).not.toBeInTheDocument();
    });
    expect(app.crm.customerRequests.filter((r) => r.method === "DELETE")).toHaveLength(1);
  });

  it("Adding_an_email_the_customer_has_says_so", async () => {
    const user = userEvent.setup();
    await openDetails();
    await user.click(within(section("Email addresses")).getByRole("button", { name: "Add an email address" }));
    await user.type(within(dialog()).getByRole("textbox", { name: /Email address/ }), "Customer2@Example.com");
    await user.click(within(dialog()).getByRole("button", { name: "Add" }));
    expect(await within(dialog()).findByRole("alert")).toHaveTextContent("This customer already has this email address.");
    expect(within(dialog()).getByRole("textbox", { name: /Email address/ })).toHaveValue("Customer2@Example.com");
    await noAxeViolations();
  });

  it("A_read_only_person_sees_no_write_control", async () => {
    await openDetails(withConsents({ possibleDuplicate: true }), { stores: [readOnly] });
    const panel = screen.getByRole("tabpanel", { name: "Details" });
    expect(within(panel).queryAllByRole("button")).toEqual([]);
    expect(screen.queryByRole("button", { name: "Not a duplicate" })).not.toBeInTheDocument();
    // The states are still shown.
    expect(point("(555) 010-0001")).toHaveTextContent("Agreed to texts on 12 Dec 2026");
    expect(point("customer1@example.com")).toHaveTextContent("Email bounced on 10 Dec 2026");
    await noAxeViolations();
  });

  it("Write_controls_follow_customer_write_at_any_store_not_the_selected_one", async () => {
    // Harbor, the store kept as selected, only reads customers; Bay may change them.
    const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", roles: ["Office"], permissions: ["customer.read"] });
    const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", roles: ["Office"], permissions: ["customer.read", "customer.write"] });
    sessionStorage.setItem(`dd.crm.store.${fakeMe.userId}`, crmStoreIds.harbor);
    await openDetails(withConsents({ possibleDuplicate: true }), { stores: [harbor, bay] });
    expect(screen.getByRole("combobox", { name: "Store" })).toHaveValue(crmStoreIds.harbor);
    expect(within(section("Profile")).getByRole("button", { name: "Edit profile" })).toBeInTheDocument();
    expect(within(point("(555) 010-0003")).getByRole("button", { name: "Record agreement" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Not a duplicate" })).toBeInTheDocument();
  });

  it("Profile_shows_the_customer_and_its_editing_sends_only_what_changed", async () => {
    const user = userEvent.setup();
    // The primary store is one the person cannot write at: an untouched store must not be sent (the server would refuse it).
    const app = await openDetails(customer360(1, { primaryRooftopId: crmStoreIds.office, preferredLanguage: "es" }));
    const profile = section("Profile");
    expect(profile).toHaveTextContent("A person");
    expect(profile).toHaveTextContent("Prospect");
    expect(within(profile).getByText("Preferred language").nextElementSibling).toHaveTextContent(/^es$/);
    expect(within(profile).getByText("Added on").nextElementSibling).toHaveTextContent("1 Dec 2026");
    await user.click(within(profile).getByRole("button", { name: "Edit profile" }));
    const edit = within(dialog());
    expect(edit.queryByRole("textbox", { name: /language/i })).not.toBeInTheDocument();
    await noAxeViolations();
    await user.clear(edit.getByRole("textbox", { name: "First name" }));
    await user.type(edit.getByRole("textbox", { name: "First name" }), "Jordan Lee");
    await user.selectOptions(edit.getByRole("combobox", { name: "Preferred contact" }), "Texts");
    await user.click(edit.getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    const patch = app.crm.customerRequests.find((r) => r.method === "PATCH");
    expect(patch?.body).toEqual({ firstName: "Jordan Lee", preferredContactMethod: "Sms" });
    expect(patch?.ifMatch).toBe('"AAAAAAAAB9E="');
    expect(await screen.findByRole("heading", { level: 1, name: "Jordan Lee Sample" })).toBeInTheDocument();
  });

  it("Profile_with_nothing_changed_sends_nothing", async () => {
    const user = userEvent.setup();
    const app = await openDetails();
    await user.click(within(section("Profile")).getByRole("button", { name: "Edit profile" }));
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(app.crm.customerRequests.filter((r) => r.method === "PATCH")).toHaveLength(0);
  });

  it("Profile_stale_keeps_typed_text_and_Reload_reads_again", async () => {
    const user = userEvent.setup();
    const app = await openDetails();
    await user.click(within(section("Profile")).getByRole("button", { name: "Edit profile" }));
    const edit = within(dialog());
    await user.clear(edit.getByRole("textbox", { name: "Last name" }));
    await user.type(edit.getByRole("textbox", { name: "Last name" }), "Example");
    // A colleague changes the stage meanwhile.
    const stored = app.crm.state.customers.customers[0] as Customer360;
    stored.rowVersion = "AAAAAAAAB9I=";
    stored.lifecycleStage = "Customer";
    await user.click(edit.getByRole("button", { name: "Save" }));
    const alert = await edit.findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    expect(alert).toHaveTextContent("Reload to see the record as it is now. What you typed stays.");
    expect(edit.getByRole("textbox", { name: "Last name" })).toHaveValue("Example");
    await noAxeViolations();
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    // Their change arrives in the fields left alone; the typed name stays.
    await waitFor(() => {
      expect(edit.getByRole("combobox", { name: "Stage" })).toHaveValue("Customer");
    });
    expect(edit.getByRole("textbox", { name: "Last name" })).toHaveValue("Example");
    expect(edit.queryByRole("alert")).not.toBeInTheDocument();
    expect(app.crm.customerRequests.filter((r) => r.method === "PATCH")).toHaveLength(1);
    await user.click(edit.getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    const patches = app.crm.customerRequests.filter((r) => r.method === "PATCH");
    expect(patches[1]?.body).toEqual({ lastName: "Example" });
    expect(patches[1]?.ifMatch).toBe('"AAAAAAAAB9I="');
    expect(section("Profile")).toHaveTextContent("Customer");
  });

  // Final review B Minor 4: a field both people changed keeps the person's own value, and a line under it says the colleague's.
  it("Profile_fields_both_changed_keep_mine_and_say_the_colleague_s_after_Reload", async () => {
    const user = userEvent.setup();
    const app = await openDetails();
    await user.click(within(section("Profile")).getByRole("button", { name: "Edit profile" }));
    const edit = within(dialog());
    await user.clear(edit.getByRole("textbox", { name: "Last name" }));
    await user.type(edit.getByRole("textbox", { name: "Last name" }), "Example");
    await user.selectOptions(edit.getByRole("combobox", { name: "Stage" }), "Lost");
    // A colleague changed both fields meanwhile, and the preferred contact, which the person left alone.
    const stored = app.crm.state.customers.customers[0] as Customer360;
    stored.rowVersion = "AAAAAAAAB9I=";
    stored.lastName = "Placeholder";
    stored.lifecycleStage = "Customer";
    stored.preferredContactMethod = "Call";
    await user.click(edit.getByRole("button", { name: "Save" }));
    await user.click(within(await edit.findByRole("alert")).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(edit.getByRole("combobox", { name: "Preferred contact" })).toHaveValue("Call");
    });
    expect(edit.getByRole("combobox", { name: "Preferred contact" })).not.toHaveAccessibleDescription(/Someone else/);
    expect(edit.getByRole("textbox", { name: "Last name" })).toHaveValue("Example");
    expect(edit.getByRole("textbox", { name: "Last name" })).toHaveAccessibleDescription("Someone else changed this to Placeholder. Save keeps yours.");
    expect(edit.getByRole("combobox", { name: "Stage" })).toHaveValue("Lost");
    expect(edit.getByRole("combobox", { name: "Stage" })).toHaveAccessibleDescription("Someone else changed this to Customer. Save keeps yours.");
    await noAxeViolations();
    await user.click(edit.getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(app.crm.customerRequests.filter((r) => r.method === "PATCH")[1]?.body).toEqual({ lastName: "Example", lifecycleStage: "Lost" });
  });

  it("Profile_field_errors_show_on_the_fields", async () => {
    const user = userEvent.setup();
    const app = await openDetails();
    await user.click(within(section("Profile")).getByRole("button", { name: "Edit profile" }));
    const edit = within(dialog());
    await user.click(edit.getByRole("radio", { name: "A business" }));
    await user.click(edit.getByRole("button", { name: "Save" }));
    expect(await edit.findByText("Enter the company name.")).toBeInTheDocument();
    expect(app.crm.customerRequests.filter((r) => r.method === "PATCH")).toHaveLength(0);
    // The server's own refusal of a field lands on it too.
    app.crm.state.customers.failing[`PATCH /api/customers/${id}`] = {
      status: 400,
      slug: "validation-failed",
      title: "The request is not valid.",
      times: 1,
      extra: { errors: { companyName: "At most 200 characters." } },
    };
    await user.type(edit.getByRole("textbox", { name: /Company name/ }), "Harbor Fleet Example LLC");
    await user.click(edit.getByRole("button", { name: "Save" }));
    expect(await edit.findByText("At most 200 characters.")).toBeInTheDocument();
    await noAxeViolations();
  });

  // Task 13 review I3: no answer, or any 5xx but the API's own "unavailable", may have saved; a 503 service-unavailable or a 4xx did not.
  const outcomes = [
    { what: "500 server-error", failure: { status: 500, slug: "server-error", title: "x", times: 1 }, unclear: true },
    { what: "502 from a proxy", failure: { status: 502, slug: "bad-gateway", title: "x", times: 1 }, unclear: true },
    { what: "504 from a proxy", failure: { status: 504, slug: "gateway-timeout", title: "x", times: 1 }, unclear: true },
    { what: "no answer", failure: { status: 0, slug: "", title: "", times: 1, network: true }, unclear: true },
    { what: "503 service-unavailable", failure: { status: 503, slug: "service-unavailable", title: "x", times: 1 }, unclear: false },
    { what: "429", failure: { status: 429, slug: "too-many-requests", title: "Too many requests.", times: 1 }, unclear: false },
  ];

  async function sayOutcome(app: ReturnType<typeof renderCrmArea>, reads: number, unclear: boolean, notSaved: string) {
    const alert = await within(dialog()).findByRole("alert");
    if (unclear) {
      expect(alert).toHaveTextContent(/We could not tell whether the (change|profile) was saved\./);
      expect(alert).toHaveTextContent("The customer was read again. Check it before you try again.");
      expect(alert).not.toHaveTextContent(notSaved);
      await waitFor(() => {
        expect(app.crm.customerRequests.filter((r) => r.method === "GET").length).toBeGreaterThan(reads);
      });
    } else {
      expect(alert).toHaveTextContent(notSaved);
      expect(alert).not.toHaveTextContent("We could not tell");
    }
    await noAxeViolations();
  }

  it.each(outcomes)("Profile save with $what says what is known", async ({ failure, unclear }) => {
    const user = userEvent.setup();
    const app = await openDetails();
    app.crm.state.customers.failing[`PATCH /api/customers/${id}`] = { ...failure };
    await user.click(within(section("Profile")).getByRole("button", { name: "Edit profile" }));
    await user.type(within(dialog()).getByRole("textbox", { name: "First name" }), "x");
    const reads = app.crm.customerRequests.filter((r) => r.method === "GET").length;
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await sayOutcome(app, reads, unclear, "The profile was not saved.");
    if (unclear) expect(within(dialog()).getByRole("alert")).toHaveTextContent("We could not tell whether the profile was saved.");
  });

  it.each(outcomes)("Adding a phone with $what says what is known", async ({ failure, unclear }) => {
    const user = userEvent.setup();
    const app = await openDetails();
    app.crm.state.customers.failing[`POST /api/customers/${id}/phones`] = { ...failure };
    await user.click(within(section("Phone numbers")).getByRole("button", { name: "Add a phone number" }));
    await user.type(within(dialog()).getByRole("textbox", { name: /Phone number/ }), "(555) 010-0055");
    const reads = app.crm.customerRequests.filter((r) => r.method === "GET").length;
    await user.click(within(dialog()).getByRole("button", { name: "Add" }));
    await sayOutcome(app, reads, unclear, "It was not added.");
  });

  it.each(outcomes.slice(0, 4))("Removing a phone with $what says we could not tell", async ({ failure }) => {
    const user = userEvent.setup();
    const app = await openDetails();
    app.crm.state.customers.failing[`DELETE /api/customers/${id}/phones/${withConsents().phones[1]?.id ?? ""}`] = { ...failure };
    await user.click(within(point("(555) 010-0002")).getByRole("button", { name: "Remove" }));
    const reads = app.crm.customerRequests.filter((r) => r.method === "GET").length;
    await user.click(within(dialog()).getByRole("button", { name: "Remove" }));
    await sayOutcome(app, reads, true, "It was not removed.");
  });

  it.each(outcomes.slice(0, 4))("Clearing a bounce with $what says we could not tell", async ({ failure }) => {
    const user = userEvent.setup();
    const app = await openDetails();
    app.crm.state.customers.failing[`DELETE /api/customers/${id}/emails/${withConsents().emails[0]?.id ?? ""}/undeliverable`] = { ...failure };
    await user.click(within(point("customer1@example.com")).getByRole("button", { name: "Clear the bounce" }));
    const reads = app.crm.customerRequests.filter((r) => r.method === "GET").length;
    await user.click(within(dialog()).getByRole("button", { name: "Clear the bounce" }));
    await sayOutcome(app, reads, true, "The bounce was not cleared.");
  });

  it("Primary_store_choices_keep_the_current_store_and_offer_none", async () => {
    const user = userEvent.setup();
    const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", permissions: salespersonCodes });
    const app = await openDetails(customer360(1, { primaryRooftopId: crmStoreIds.office }), { stores: [exampleStore, bay] });
    await user.click(within(section("Profile")).getByRole("button", { name: "Edit profile" }));
    const select = within(dialog()).getByRole("combobox", { name: "Primary store" });
    expect(within(select).getAllByRole("option").map((o) => o.textContent)).toEqual([
      "No primary store",
      "Bay Motors",
      "Example Motors",
      "A store you do not work at",
    ]);
    expect(select).toHaveValue(crmStoreIds.office);
    await user.selectOptions(select, "No primary store");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(app.crm.customerRequests.find((r) => r.method === "PATCH")?.body).toEqual({ primaryRooftopId: null });
  });

  it("Sections_follow_lead_deal_and_repair_order_reading", async () => {
    const full = customer360(1, {
      vehicles: [{ id: crmId("e1", 1), vehicleId: crmId("e2", 1), vin: "1EXAMPLE0VIN00001", year: 2022, make: "Example", model: "Roadster", trim: "Touring", relationship: "Owner", fromDate: null, toDate: null }],
      deals: [{ id: crmId("e3", 1), rooftopId: exampleStore.rooftopId, dealNumber: "D-1042", type: "Retail", status: "Contracted", role: "Buyer", createdAt: "2026-12-03T15:00:00Z", contractedAt: null, deliveredAt: null }],
      repairOrders: [{ id: crmId("e4", 1), rooftopId: exampleStore.rooftopId, roNumber: "RO-5521", vehicleId: crmId("e2", 1), status: "Closed", openedAt: "2026-12-02T15:00:00Z", closedAt: "2026-12-03T15:00:00Z" }],
    });
    await openDetails(full, { stores: [crmStore({ ...exampleStore, permissions: [...salespersonCodes, "ro.read"] })] });
    expect(section("Leads at your stores")).toHaveTextContent("None.");
    expect(section("Vehicles")).toHaveTextContent("2022 Example Roadster Touring");
    expect(section("Vehicles")).toHaveTextContent("Owner");
    expect(section("Vehicles")).toHaveTextContent("VIN 1EXAMPLE0VIN00001");
    expect(section("Deals")).toHaveTextContent("Deal D-1042");
    expect(section("Deals")).toHaveTextContent("Retail, Contracted, Buyer");
    expect(section("Repair orders")).toHaveTextContent("Repair order RO-5521");
    expect(section("Repair orders")).toHaveTextContent("Closed");
    await noAxeViolations();
  });

  it("Sections_the_person_may_not_read_are_left_out", async () => {
    await openDetails(withConsents(), { stores: [readOnly] });
    expect(screen.queryByRole("heading", { level: 2, name: "Leads at your stores" })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { level: 2, name: "Opportunities at your stores" })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { level: 2, name: "Deals" })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { level: 2, name: "Repair orders" })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 2, name: "Vehicles" })).toBeInTheDocument();
  });

  it("Leads_and_opportunities_name_their_salesperson_as_sent", async () => {
    const leadId = crmId("f1", 1);
    await openDetails(
      customer360(1, {
        leads: [
          { id: leadId, rooftopId: exampleStore.rooftopId, type: "Sales", status: "Working", receivedAt: "2026-12-12T15:00:00Z", assignedUserId: crmId("b0", 7), duplicateOfLeadId: null, assignedUserDisplayName: "Name unavailable" },
          { id: crmId("f1", 2), rooftopId: exampleStore.rooftopId, type: "Service", status: "New", receivedAt: "2026-12-14T15:00:00Z", assignedUserId: null, duplicateOfLeadId: null, assignedUserDisplayName: null },
        ],
        opportunities: [
          { id: crmId("f5", 1), rooftopId: exampleStore.rooftopId, leadId, stage: "AppointmentSet", salespersonId: crmId("b0", 8), expectedCloseDate: "2026-12-31", dealId: null, salespersonDisplayName: "Casey Placeholder" },
        ],
      }),
    );
    const leads = section("Leads at your stores");
    expect(within(leads).getByRole("link", { name: "Sales lead, Working" })).toHaveAttribute("href", `/crm/leads/${leadId}`);
    expect(leads).toHaveTextContent("Example Motors, received 12 Dec 2026, assigned to Name unavailable");
    expect(leads).toHaveTextContent("Service lead, New");
    expect(leads).toHaveTextContent("assigned to nobody");
    const opportunities = section("Opportunities at your stores");
    expect(opportunities).toHaveTextContent("Appointment set");
    expect(opportunities).toHaveTextContent("Casey Placeholder");
    expect(opportunities).toHaveTextContent("expected to close 31 Dec 2026");
    expect(within(opportunities).getByRole("link", { name: "Open its lead" })).toHaveAttribute("href", `/crm/leads/${leadId}`);
    await noAxeViolations();
  });
});

describe("profilePatch", () => {
  const opened: ProfileValues = { type: "Individual", firstName: "Jordan", lastName: "Sample", companyName: "", preferredContactMethod: "", lifecycleStage: "Prospect", primaryRooftopId: "" };
  it("sends only the changed keys, blanks as null", () => {
    expect(profilePatch(opened, opened)).toEqual({});
    expect(profilePatch(opened, { ...opened, firstName: "  " })).toEqual({ firstName: null });
    expect(profilePatch(opened, { ...opened, lastName: " Example " })).toEqual({ lastName: "Example" });
    expect(profilePatch(opened, { ...opened, preferredContactMethod: "Email", primaryRooftopId: exampleStore.rooftopId })).toEqual({
      preferredContactMethod: "Email",
      primaryRooftopId: exampleStore.rooftopId,
    });
    expect(profilePatch({ ...opened, preferredContactMethod: "Sms" }, opened)).toEqual({ preferredContactMethod: null });
  });
  it("a name only re-spaced is not a change", () => {
    expect(profilePatch(opened, { ...opened, firstName: " Jordan " })).toEqual({});
  });
});
