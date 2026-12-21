import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { crmStore, exampleStore, salespersonCodes } from "../../../test/fixtures/crm";
import { consent, phonePoint, sensitiveFixture } from "../../../test/fixtures/crmCustomers";
import { recordFirstResponse } from "../../../test/fixtures/crmLeads";
import {
  bayPacific,
  bayReadOnly,
  colleague,
  customerAppointment,
  harbor,
  leadCustomer,
  leadDetail,
  leadOf,
  me,
  openLead,
  opportunityDetail,
  workspaceStoreId,
  workspaceCustomer,
  type LeadPageOptions,
} from "../../../test/crmWorkspace";
import { renderCrmArea } from "../../../test/crmArea";
import { appSettled } from "../../../test/settled";
import { crmKeys } from "../crmKeys";

/**
 * The lead page (design 5.2 screen 3). Every write: If-Match from the version read; a change someone else made first is refused (412)
 * and, after Reload, the body sent leaves their change intact (the stored row really changes underneath in those tests). The clock reads
 * 10:00 AM Eastern on 18 Dec 2026.
 */
type App = Awaited<ReturnType<typeof openLead>>;
const leadPanel = () => screen.getByRole("region", { name: "Lead" });
const dialog = () => screen.getByRole("dialog");
const statusHeading = () => within(leadPanel()).getByRole("heading", { name: "Status" });
const requestsOf = (app: App, operation: string) => app.crm.leadRequests.filter((r) => r.operation === operation);
const stored = (app: App) => {
  const lead = app.crm.state.leads.leads[0];
  if (lead === undefined) throw new Error("No stored lead.");
  return lead;
};
/** The value beside a fact's name in the lead's facts. */
function fact(name: string): HTMLElement {
  const term = within(leadPanel()).getByText(name, { selector: "dt" });
  return term.nextElementSibling as HTMLElement;
}
const manager = crmStore({ ...exampleStore, roles: ["SalesManager"], permissions: [...salespersonCodes, "lead.assign"] });
const morgan = colleague;
const riley = { userId: "00000000-0000-4000-8000-0000000000b3", displayName: "Riley Placeholder" };
const storeKey = workspaceStoreId.toLowerCase();

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

async function open(options: LeadPageOptions = {}) {
  const app = await openLead(options);
  await within(leadPanel()).findByRole("heading", { name: "Status" });
  await appSettled();
  return app;
}

/** Someone else changes the stored lead (its data and its version) after the page read it. */
function changedBySomeoneElse(app: App, change: Parameters<typeof leadDetail>[0]) {
  Object.assign(stored(app), change, { rowVersion: "AAAAAAAAZZ1=" });
}

async function openClose(user: ReturnType<typeof userEvent.setup>) {
  await user.click(within(leadPanel()).getByRole("button", { name: "Close this lead" }));
  expect(dialog()).toHaveAccessibleName("Close this lead");
}

describe("Lead page", () => {
  it("Loading_shows_a_status", async () => {
    const lead = leadDetail();
    const app = renderCrmArea(`/crm/leads/${lead.id}`, {
      crm: { customers: [leadCustomer(lead, [opportunityDetail()])], leads: { leads: [lead], opportunities: [opportunityDetail()] } },
    });
    const held = app.crm.hold("GET", `/api/leads/${lead.id}`);
    await held.arrived;
    expect(await screen.findByText("Loading the lead")).toBeInTheDocument();
    expect(document.title).toContain("Lead");
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    expect(await screen.findByRole("heading", { level: 1, name: "Jordan Sample" })).toBeInTheDocument();
  });

  it("Not_a_record_id_reads_nothing_and_is_not_found", async () => {
    const app = renderCrmArea("/crm/leads/not-a-lead");
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(app.crm.leadRequests).toHaveLength(0);
  });

  it("A_lead_outside_the_person_s_stores_is_the_area_s_not_found_page", async () => {
    const app = await openLead({ lead: leadDetail({ rooftopId: "00000000-0000-4000-8000-0000000000e9" }) });
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(requestsOf(app, "getLead")).toHaveLength(1);
    expect(app.crm.customerRequests).toHaveLength(0);
    await noAxeViolations();
  });

  it("A_customers_only_person_visiting_a_lead_gets_not_found_and_nothing_is_read", async () => {
    const app = await openLead({ stores: [crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read"] })] });
    expect(screen.getByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(app.crm.leadRequests).toHaveLength(0);
  });

  it("Failed_says_so_and_Try_again_reads_again", async () => {
    const user = userEvent.setup();
    const lead = leadDetail();
    // A 5xx read is retried by the app twice: three refusals fail the whole read.
    renderCrmArea(`/crm/leads/${lead.id}`, {
      crm: {
        customers: [leadCustomer(lead, [opportunityDetail()])],
        leads: { leads: [lead], opportunities: [opportunityDetail()], refuse: { getLead: { status: 503, slug: "service-unavailable", times: 3 } } },
      },
    });
    expect(await screen.findByText("The lead could not be loaded", {}, { timeout: 15_000 })).toBeInTheDocument();
    await noAxeViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await within(leadPanel()).findByRole("heading", { name: "Status" })).toBeInTheDocument();
  }, 30_000);

  it("Facts_in_the_lead_s_store_time_with_Name_unavailable_as_sent", async () => {
    const bay = crmStore({ ...bayPacific, permissions: salespersonCodes });
    const app = await open({
      stores: [bay],
      viewerZone: "Europe/London",
      lead: leadDetail({
        rooftopId: bay.rooftopId,
        receivedAt: "2026-12-18T16:00:00Z",
        firstResponseAt: "2026-12-18T16:12:00Z",
        assignedUserId: morgan.userId,
        assignedUserDisplayName: "Name unavailable",
      }),
      opportunities: [opportunityDetail({ rooftopId: bay.rooftopId })],
    });
    expect(screen.getByRole("heading", { level: 1, name: "Jordan Sample" }).closest('[class*="_header_"]')).not.toBeNull();
    expect(document.title).toContain("Lead");
    expect(document.title).not.toContain("Jordan");
    expect(screen.getByText("This lead is at Bay Motors.")).toBeInTheDocument();
    expect(screen.getByText("Times are in Pacific Time, the store's time zone.")).toBeInTheDocument();
    expect(fact("Source")).toHaveTextContent("Example Cars Online");
    expect(fact("Type")).toHaveTextContent("Sales lead");
    expect(fact("Vehicle of interest")).toHaveTextContent("2025 Example Hybrid");
    expect(fact("Trade-in")).toHaveTextContent("2016 sedan, 80,000 miles");
    expect(fact("Received")).toHaveTextContent("18 Dec 2026, 8:00 AM");
    expect(fact("First response")).toHaveTextContent("18 Dec 2026, 8:12 AM, after 12 minutes");
    expect(fact("Assigned to")).toHaveTextContent("Name unavailable");
    expect(within(leadPanel()).getByText("Working")).toBeInTheDocument();
    expect(fact("Stage")).toHaveTextContent("Contacted");
    // Only the lead's id is in the address.
    expect(app.location()).toBe(`/crm/leads/${leadOf(1).id}`);
    await noAxeViolations();
  });

  it("A_lead_nobody_answered_says_No_response_yet_and_nothing_missing_reads_Not_given", async () => {
    await open({ lead: leadDetail({ desiredYear: null, desiredMake: null, desiredModel: "Hybrid", tradeInDescription: null }) });
    expect(fact("First response")).toHaveTextContent("No response yet");
    expect(fact("Vehicle of interest")).toHaveTextContent("Hybrid");
    expect(fact("Trade-in")).toHaveTextContent("None");
    expect(screen.queryByText("Times are in", { exact: false })).not.toBeInTheDocument();
  });

  it("A_released_lead_measures_from_its_release", async () => {
    await open({
      lead: leadDetail({ receivedAt: "2026-12-17T13:00:00Z", releasedAt: "2026-12-18T13:00:00Z", firstResponseAt: "2026-12-18T14:05:00Z" }),
    });
    expect(fact("Response clock started")).toHaveTextContent("18 Dec 2026, 8:00 AM. The lead was held while the account was paused.");
    expect(fact("First response")).toHaveTextContent("18 Dec 2026, 9:05 AM, after 1 hour 5 minutes");
  });

  it("A_nameless_customer_reads_Customer_with_no_name", async () => {
    await open({ lead: leadDetail({ customerDisplayName: null }) });
    expect(screen.getByRole("heading", { level: 1, name: "Customer with no name" })).toBeInTheDocument();
  });

  it("A_duplicate_links_the_earlier_lead_by_id_only_and_offers_work_after_all", async () => {
    const earlier = "00000000-0000-4000-801a-000000000009";
    await open({ lead: leadDetail({ status: "Duplicate", duplicateOfLeadId: earlier, assignedUserId: null, assignedUserDisplayName: null }), opportunities: [] });
    expect(within(leadPanel()).getByText("Duplicate of an earlier lead.")).toBeInTheDocument();
    expect(within(leadPanel()).getByRole("link", { name: "Open the earlier lead" })).toHaveAttribute("href", `/crm/leads/${earlier}`);
    expect(within(leadPanel()).getByRole("button", { name: "Work this lead after all" })).toBeInTheDocument();
    expect(within(leadPanel()).getByText("It is not assigned to anyone and has no opportunity.")).toBeInTheDocument();
    expect(within(leadPanel()).getByText("This lead has no opportunity.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("A_service_lead_has_no_opportunity_and_closing_says_nothing_about_one", async () => {
    const user = userEvent.setup();
    const app = await open({ lead: leadDetail({ type: "Service" }), opportunities: [] });
    expect(fact("Type")).toHaveTextContent("Service lead");
    expect(within(leadPanel()).getByText("This lead has no opportunity.")).toBeInTheDocument();
    await openClose(user);
    expect(dialog()).not.toHaveTextContent("Its open opportunity is marked lost with the same reason.");
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Went elsewhere");
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "changeLeadStatus")).toHaveLength(1);
    expect(requestsOf(app, "getOpportunity")).toHaveLength(0);
    expect(requestsOf(app, "changeOpportunityStage")).toHaveLength(0);
  });

  it("The_BDC_agent_is_named_from_the_store_s_people", async () => {
    await open({ lead: leadDetail({ bdcUserId: morgan.userId }), work: { people: { [storeKey]: [me, morgan] } } });
    expect(fact("BDC agent")).toHaveTextContent("Morgan Example");
  });

  it("A_BDC_agent_not_listed_reads_no_longer_works_here", async () => {
    await open({ lead: leadDetail({ bdcUserId: riley.userId }), work: { people: { [storeKey]: [me] } } });
    expect(fact("BDC agent")).toHaveTextContent("Someone who can no longer work leads here");
  });

  it("No_BDC_agent_no_line", async () => {
    await open();
    expect(within(leadPanel()).queryByText("BDC agent", { selector: "dt" })).not.toBeInTheDocument();
  });

  it("Two_stores_a_lead_where_the_person_has_lead_read_only_shows_no_status_stage_or_assign_control_and_no_composer", async () => {
    // Salesperson at Harbor Motors (selected), read only at West Bay Motors, where the lead is.
    const westBay = crmStore({ ...bayReadOnly, name: "West Bay Motors" });
    const harborWriter = crmStore({ ...harbor });
    const app = await open({
      stores: [harborWriter, westBay],
      lead: leadDetail({ rooftopId: westBay.rooftopId, status: "New" }),
      opportunities: [opportunityDetail({ rooftopId: westBay.rooftopId })],
    });
    expect(screen.getByRole("combobox", { name: "Store" })).toHaveValue(harborWriter.rooftopId);
    expect(within(leadPanel()).queryAllByRole("button")).toHaveLength(0);
    expect(within(leadPanel()).queryByRole("combobox")).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Write to the customer" })).not.toBeInTheDocument();
    expect(screen.getByText("You cannot write to customers for West Bay Motors. Ask a manager if you need to.")).toBeInTheDocument();
    expect(app.crm.leadRequests.filter((r) => r.method !== "GET")).toHaveLength(0);
    await noAxeViolations();
  });

  it("A_lead_at_a_store_other_than_the_selected_one_acts_for_the_lead_s_store", async () => {
    const westBay = crmStore({ ...bayPacific, name: "West Bay Motors", permissions: salespersonCodes });
    const harborWriter = crmStore({ ...harbor });
    await open({
      stores: [harborWriter, westBay],
      lead: leadDetail({ rooftopId: westBay.rooftopId }),
      opportunities: [opportunityDetail({ rooftopId: westBay.rooftopId })],
    });
    expect(screen.getByRole("combobox", { name: "Store" })).toHaveValue(harborWriter.rooftopId);
    expect(screen.getByText("This lead is at West Bay Motors.")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Write to the customer" })).toHaveTextContent("Sending from West Bay Motors");
    expect(within(leadPanel()).getByRole("button", { name: "Close this lead" })).toBeInTheDocument();
  });

  it("History_is_shown_on_arrival_then_Tasks_and_appointments_and_Details", async () => {
    await open();
    expect(screen.getAllByRole("tab").map((t) => t.textContent)).toEqual(["History", "Tasks and appointments", "Details"]);
    expect(screen.getByRole("tab", { name: "History" })).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("link", { name: "Open the customer's page" })).toHaveAttribute("href", `/crm/customers/${leadDetail().customerId}`);
  });

  // Task 16 review I2 on the lead page: a past appointment someone moved to a later day; its Reschedule dialog says where it went.
  it("A_held_Reschedule_dialog_says_where_a_moved_appointment_went", async () => {
    const user = userEvent.setup();
    const app = await open({
      work: { appointments: [customerAppointment(5, { scheduledStart: "2026-12-17T15:00:00Z", scheduledEnd: "2026-12-17T16:00:00Z", reminderDueAt: null })] },
    });
    await user.click(screen.getByRole("tab", { name: "Tasks and appointments" }));
    const appointments = await screen.findByRole("region", { name: "Appointments" });
    await user.click(await within(appointments).findByRole("button", { name: "Show past appointments" }));
    const past = within(appointments).getByRole("list", { name: "Past appointments" });
    await user.click(within(past).getByRole("button", { name: "Reschedule" }));
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Ask about the trade");
    const stored = app.crm.state.work.appointments[0];
    if (stored === undefined) throw new Error("no appointment");
    stored.scheduledStart = "2026-12-21T15:00:00.000Z";
    stored.scheduledEnd = "2026-12-21T16:00:00.000Z";
    stored.rowVersion = "AAAAAAAAMOVE=";
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await user.click(await within(dialog()).findByRole("button", { name: "Reload" }));
    expect(await within(dialog()).findByText("This appointment is now on Monday, 21 Dec 2026, under Today and later.")).toBeInTheDocument();
    expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Ask about the trade");
    await noAxeViolations();
  });

  it("Mark_as_working_sends_If_Match_and_focuses_the_status", async () => {
    const user = userEvent.setup();
    const app = await open({ lead: leadDetail({ status: "New" }) });
    await noAxeViolations();
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as working" }));
    await waitFor(() => {
      expect(within(leadPanel()).getByText("Working")).toBeInTheDocument();
    });
    expect(requestsOf(app, "changeLeadStatus")[0]?.body).toEqual({ status: "Working" });
    expect(requestsOf(app, "changeLeadStatus")[0]?.ifMatch).toBe(`"${leadDetail().rowVersion}"`);
    expect(await screen.findAllByText("Lead marked as working.")).not.toHaveLength(0);
    await waitFor(() => {
      expect(statusHeading()).toHaveFocus();
    });
    expect(within(leadPanel()).getByRole("button", { name: "Mark as converted" })).toBeInTheDocument();
  });

  it("Two_clicks_in_one_moment_change_the_status_once", async () => {
    const app = await open({ lead: leadDetail({ status: "New" }) });
    const button = within(leadPanel()).getByRole("button", { name: "Mark as working" });
    act(() => {
      fireEvent.click(button);
      fireEvent.click(button);
    });
    await waitFor(() => {
      expect(within(leadPanel()).getByText("Working")).toBeInTheDocument();
    });
    await appSettled();
    expect(requestsOf(app, "changeLeadStatus")).toHaveLength(1);
  });

  it("A_stale_Mark_as_working_says_so_and_after_Reload_leaves_the_colleague_s_change", async () => {
    const user = userEvent.setup();
    const app = await open({ lead: leadDetail({ status: "New" }), work: { people: { [storeKey]: [me, morgan] } } });
    changedBySomeoneElse(app, { assignedUserId: morgan.userId, assignedUserDisplayName: morgan.displayName });
    const button = within(leadPanel()).getByRole("button", { name: "Mark as working" });
    await user.click(button);
    const alert = await within(leadPanel()).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    expect(button).toHaveFocus();
    await noAxeViolations();
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(fact("Assigned to")).toHaveTextContent("Morgan Example");
    });
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as working" }));
    await waitFor(() => {
      expect(stored(app).status).toBe("Working");
    });
    expect(requestsOf(app, "changeLeadStatus")[1]?.body).toEqual({ status: "Working" });
    expect(requestsOf(app, "changeLeadStatus")[1]?.ifMatch).toBe('"AAAAAAAAZZ1="');
    expect(stored(app).assignedUserId).toBe(morgan.userId);
  });

  // Task 13 review m2: after the inline Reload, focus goes to the button pressed when it is still offered, else the Status heading.
  it("After_the_inline_Reload_focus_returns_to_Mark_as_working_when_it_is_still_offered", async () => {
    const user = userEvent.setup();
    const app = await open({ lead: leadDetail({ status: "New" }), work: { people: { [storeKey]: [me, morgan] } } });
    changedBySomeoneElse(app, { assignedUserId: morgan.userId, assignedUserDisplayName: morgan.displayName });
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as working" }));
    await user.click(within(await within(leadPanel()).findByRole("alert")).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(leadPanel()).getByRole("button", { name: "Mark as working" })).toHaveFocus();
    });
  });

  it("After_the_inline_Reload_focus_goes_to_the_Status_heading_when_the_move_is_gone", async () => {
    const user = userEvent.setup();
    const app = await open({ lead: leadDetail({ status: "New" }) });
    changedBySomeoneElse(app, { status: "Working" });
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as working" }));
    await user.click(within(await within(leadPanel()).findByRole("alert")).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(statusHeading()).toHaveFocus();
    });
    expect(within(leadPanel()).queryByRole("button", { name: "Mark as working" })).not.toBeInTheDocument();
  });

  // Task 13 review m3: the Converted dialog's sentence follows the opportunity.
  it.each([
    { what: "an open opportunity", opportunities: undefined, lead: leadDetail(), says: "This cannot be undone. Its follow-up steps stop. Its opportunity stays open until the deal is booked." },
    { what: "a sold opportunity", opportunities: [opportunityDetail({ stage: "Sold" })], lead: leadDetail(), says: "This cannot be undone. Its follow-up steps stop. Its opportunity is already sold." },
    { what: "no opportunity", opportunities: [], lead: leadDetail({ type: "Service" }), says: "This cannot be undone. Its follow-up steps stop." },
  ])("The Converted dialog for a lead with $what says the right thing", async ({ opportunities, lead, says }) => {
    const user = userEvent.setup();
    await open(opportunities === undefined ? { lead } : { lead, opportunities });
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as converted" }));
    expect(dialog()).toHaveAccessibleDescription(says);
  });

  it("Converted_shows_the_help_text_and_asks_first", async () => {
    const user = userEvent.setup();
    const app = await open();
    expect(within(leadPanel()).getByText("Use when the customer has bought")).toBeInTheDocument();
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as converted" }));
    expect(dialog()).toHaveAccessibleName("Mark this lead converted?");
    expect(dialog()).toHaveTextContent("This cannot be undone. Its follow-up steps stop. Its opportunity stays open until the deal is booked.");
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Keep it as it is" }));
    expect(requestsOf(app, "changeLeadStatus")).toHaveLength(0);
    expect(within(leadPanel()).getByRole("button", { name: "Mark as converted" })).toHaveFocus();
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as converted" }));
    await user.click(within(dialog()).getByRole("button", { name: "Mark as converted" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "changeLeadStatus")[0]?.body).toEqual({ status: "Converted" });
    expect(requestsOf(app, "changeOpportunityStage")).toHaveLength(0);
    await waitFor(() => {
      expect(statusHeading()).toHaveFocus();
    });
    expect(within(leadPanel()).getByText("Converted")).toBeInTheDocument();
  });

  it("A_stale_Converted_keeps_the_dialog_and_after_Reload_leaves_the_colleague_s_BDC_agent", async () => {
    const user = userEvent.setup();
    const app = await open({ work: { people: { [storeKey]: [me, morgan] } } });
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as converted" }));
    changedBySomeoneElse(app, { bdcUserId: morgan.userId });
    await user.click(within(dialog()).getByRole("button", { name: "Mark as converted" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    await noAxeViolations();
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(dialog()).queryByRole("alert")).not.toBeInTheDocument();
    });
    await user.click(within(dialog()).getByRole("button", { name: "Mark as converted" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "changeLeadStatus")[1]?.body).toEqual({ status: "Converted" });
    expect(requestsOf(app, "changeLeadStatus")[1]?.ifMatch).toBe('"AAAAAAAAZZ1="');
    expect(stored(app).bdcUserId).toBe(morgan.userId);
    expect(stored(app).status).toBe("Converted");
  });

  it.each(["Converted", "Bad", "Lost"] as const)("No_moves_and_no_Assign_for_%s", async (status) => {
    await open({ lead: leadDetail({ status }), stores: [manager], opportunities: [opportunityDetail({ stage: "Lost", lostReason: "Bought elsewhere" })] });
    expect(within(leadPanel()).queryByRole("button", { name: /Mark as|Close this lead|Assign|Reassign|Work this lead/ })).not.toBeInTheDocument();
  });

  it("A_lead_whose_opportunity_is_Sold_offers_only_Mark_as_converted", async () => {
    await open({ opportunities: [opportunityDetail({ stage: "Sold", dealId: "00000000-0000-4000-8de0-000000000001" })] });
    expect(within(leadPanel()).getByRole("button", { name: "Mark as converted" })).toBeInTheDocument();
    expect(within(leadPanel()).queryByRole("button", { name: "Close this lead" })).not.toBeInTheDocument();
    expect(within(leadPanel()).queryByRole("combobox", { name: "Move forward to" })).not.toBeInTheDocument();
    expect(fact("Stage")).toHaveTextContent("Sold");
  });

  it("Close_as_lost_changes_the_lead_then_its_opportunity_with_the_same_reason", async () => {
    const user = userEvent.setup();
    const app = await open();
    // Someone booked an appointment meanwhile: the opportunity's version moved; the close reads it again rather than stopping.
    const opportunity = app.crm.state.leads.opportunities[0];
    if (opportunity !== undefined) Object.assign(opportunity, { stage: "AppointmentSet", rowVersion: "AAAAAAAAZZ2=" });
    await openClose(user);
    expect(dialog()).toHaveTextContent("Its open opportunity is marked lost with the same reason.");
    expect(dialog()).toHaveTextContent("This cannot be undone.");
    expect(within(dialog()).getByRole("radio", { name: "Mark as lost" })).toBeChecked();
    await noAxeViolations();
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Bought from another dealer");
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(app.crm.leadRequests.filter((r) => r.method === "POST").map((r) => [r.operation, r.body, r.ifMatch])).toEqual([
      ["changeLeadStatus", { status: "Lost", reason: "Bought from another dealer" }, `"${leadDetail().rowVersion}"`],
      ["changeOpportunityStage", { stage: "Lost", lostReason: "Bought from another dealer" }, '"AAAAAAAAZZ2="'],
    ]);
    expect(await screen.findAllByText("Lead marked lost.")).not.toHaveLength(0);
    await waitFor(() => {
      expect(statusHeading()).toHaveFocus();
    });
    await waitFor(() => {
      expect(fact("Stage")).toHaveTextContent("Lost");
    });
    expect(screen.queryByText("The lead is closed, but its opportunity is still open.")).not.toBeInTheDocument();
  });

  it("Close_as_bad_too", async () => {
    const user = userEvent.setup();
    const app = await open({ lead: leadDetail({ status: "New" }) });
    await openClose(user);
    await user.click(within(dialog()).getByRole("radio", { name: "Mark as bad" }));
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Test enquiry");
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "changeLeadStatus")[0]?.body).toEqual({ status: "Bad", reason: "Test enquiry" });
    expect(requestsOf(app, "changeOpportunityStage")[0]?.body).toEqual({ stage: "Lost", lostReason: "Test enquiry" });
    expect(await screen.findAllByText("Lead marked bad.")).not.toHaveLength(0);
  });

  it("A_reason_is_required_and_at_most_200_characters_and_nothing_is_sent_without_one", async () => {
    const user = userEvent.setup();
    const app = await open();
    await openClose(user);
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    expect(within(dialog()).getByText("Give a reason.")).toBeInTheDocument();
    expect(within(dialog()).getByRole("textbox", { name: /^Reason/ })).toHaveFocus();
    await noAxeViolations();
    fireEvent.change(within(dialog()).getByRole("textbox", { name: /^Reason/ }), { target: { value: "x".repeat(201) } });
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    expect(within(dialog()).getByText("Shorten the reason: at most 200 characters.")).toBeInTheDocument();
    expect(app.crm.leadRequests.filter((r) => r.method === "POST")).toHaveLength(0);
  });

  it("When_the_opportunity_change_fails_the_page_says_so_and_Close_the_opportunity_retries_only_it", async () => {
    const user = userEvent.setup();
    const app = await open();
    app.crm.state.leads.refuse.changeOpportunityStage = { status: 409, slug: "conflict", title: "Refused." };
    await openClose(user);
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Moved away");
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    const banner = await screen.findByText("The lead is closed, but its opportunity is still open.");
    const retry = within(leadPanel()).getByRole("button", { name: "Close the opportunity" });
    await waitFor(() => {
      expect(retry).toHaveFocus();
    });
    expect(banner).toBeInTheDocument();
    await noAxeViolations();
    await user.click(retry);
    expect(dialog()).toHaveAccessibleName("Close the opportunity");
    expect(within(dialog()).getByRole("textbox", { name: /^Reason/ })).toHaveValue("Moved away");
    await user.click(within(dialog()).getByRole("button", { name: "Close the opportunity" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "changeLeadStatus")).toHaveLength(1);
    expect(requestsOf(app, "changeOpportunityStage").map((r) => r.body)).toEqual([
      { stage: "Lost", lostReason: "Moved away" },
      { stage: "Lost", lostReason: "Moved away" },
    ]);
    await waitFor(() => {
      expect(screen.queryByText("The lead is closed, but its opportunity is still open.")).not.toBeInTheDocument();
    });
    await waitFor(() => {
      expect(statusHeading()).toHaveFocus();
    });
  });

  it("A_closed_lead_with_an_open_opportunity_shows_the_banner_after_a_reload_and_asks_for_the_reason", async () => {
    const user = userEvent.setup();
    const app = await open({ lead: leadDetail({ status: "Lost" }) });
    expect(screen.getByText("The lead is closed, but its opportunity is still open.")).toBeInTheDocument();
    await user.click(within(leadPanel()).getByRole("button", { name: "Close the opportunity" }));
    expect(within(dialog()).getByRole("textbox", { name: /^Reason/ })).toHaveValue("");
    await user.click(within(dialog()).getByRole("button", { name: "Close the opportunity" }));
    expect(within(dialog()).getByText("Give a reason.")).toBeInTheDocument();
    expect(app.crm.leadRequests.filter((r) => r.method === "POST")).toHaveLength(0);
    await noAxeViolations();
  });

  it("An_unclear_opportunity_change_after_the_lead_closed_shows_the_banner_when_it_is_still_open", async () => {
    const user = userEvent.setup();
    const app = await open();
    app.crm.state.leads.refuse.changeOpportunityStage = { status: 500, slug: "server-error" };
    await openClose(user);
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Moved away");
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    expect(await screen.findByText("The lead is closed, but its opportunity is still open.")).toBeInTheDocument();
    expect(requestsOf(app, "changeLeadStatus")).toHaveLength(1);
  });

  it("A_stale_close_keeps_the_typed_Lost_reason_shows_the_stale_message_and_after_Reload_leaves_the_colleague_s_change", async () => {
    const user = userEvent.setup();
    const app = await open({ work: { people: { [storeKey]: [me, morgan] } } });
    await openClose(user);
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Price too high");
    changedBySomeoneElse(app, { assignedUserId: morgan.userId, assignedUserDisplayName: morgan.displayName });
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    expect(alert).not.toHaveTextContent("Price too high");
    expect(within(dialog()).getByRole("textbox", { name: /^Reason/ })).toHaveValue("Price too high");
    expect(requestsOf(app, "changeOpportunityStage")).toHaveLength(0);
    await noAxeViolations();
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(dialog()).queryByRole("alert")).not.toBeInTheDocument();
    });
    expect(within(dialog()).getByRole("textbox", { name: /^Reason/ })).toHaveValue("Price too high");
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "changeLeadStatus")[1]?.body).toEqual({ status: "Lost", reason: "Price too high" });
    expect(requestsOf(app, "changeLeadStatus")[1]?.ifMatch).toBe('"AAAAAAAAZZ1="');
    expect(stored(app).assignedUserId).toBe(morgan.userId);
  });

  it("A_close_someone_else_already_made_says_it_cannot_be_closed_after_Reload", async () => {
    const user = userEvent.setup();
    const app = await open();
    await openClose(user);
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Price too high");
    changedBySomeoneElse(app, { status: "Bad" });
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    await user.click(within(await within(dialog()).findByRole("alert")).getByRole("button", { name: "Reload" }));
    expect(await within(dialog()).findByText("This lead is now Bad. It cannot be closed.")).toBeInTheDocument();
    expect(within(dialog()).queryByRole("button", { name: "Close the lead" })).not.toBeInTheDocument();
    expect(within(dialog()).getByRole("textbox", { name: /^Reason/ })).toHaveValue("Price too high");
    await noAxeViolations();
  });

  // Task 13 review m6a: an unclear close that did close: "Close the opportunity" still has the typed reason (memory only).
  it("After_an_unclear_close_that_did_close_Close_the_opportunity_keeps_the_typed_reason", async () => {
    const user = userEvent.setup();
    const app = await open();
    await openClose(user);
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Moved away");
    // The lead's change is made, but its answer is a gateway's 502.
    app.crm.state.leads.refuse.changeLeadStatus = { status: 502, slug: "bad-gateway", title: "Bad gateway." };
    Object.assign(stored(app), { status: "Lost", rowVersion: "AAAAAAAAZZ7=" });
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    expect(await within(dialog()).findByRole("alert")).toHaveTextContent("We could not tell whether the lead was closed.");
    await user.click(within(dialog()).getByRole("button", { name: "Cancel" }));
    const retry = await within(leadPanel()).findByRole("button", { name: "Close the opportunity" });
    await user.click(retry);
    expect(within(dialog()).getByRole("textbox", { name: /^Reason/ })).toHaveValue("Moved away");
  });

  // Task 13 review m6b: a deal was booked while the lead was being closed.
  it("A_close_that_finds_the_opportunity_sold_meanwhile_says_so", async () => {
    const user = userEvent.setup();
    const app = await open();
    await openClose(user);
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Moved away");
    const opportunity = app.crm.state.leads.opportunities[0];
    if (opportunity !== undefined) Object.assign(opportunity, { stage: "Sold", rowVersion: "AAAAAAAAZZ8=" });
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(await within(leadPanel()).findByText("The lead is marked lost, but its opportunity was sold meanwhile.")).toBeInTheDocument();
    expect(leadPanel()).toHaveTextContent("The sale stands and nothing else was changed. Tell a manager if this lead should not have been closed.");
    expect(requestsOf(app, "changeOpportunityStage")).toHaveLength(0);
    await noAxeViolations();
  });

  it("A_428_says_reload_in_plain_words", async () => {
    const user = userEvent.setup();
    const app = await open();
    app.crm.state.leads.refuse.changeLeadStatus = { status: 428, slug: "precondition-required", title: "If-Match is required." };
    await openClose(user);
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Price too high");
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("This change needs the record's current version. Reload it and try again.");
    expect(within(alert).getByRole("button", { name: "Reload" })).toBeInTheDocument();
  });

  it.each([
    { what: "no answer", setUp: (app: App) => app.crm.state.leads.dropOn.push("changeLeadStatus") },
    { what: "the API's own 500", setUp: (app: App) => (app.crm.state.leads.refuse.changeLeadStatus = { status: 500, slug: "server-error" }) },
  ])("An unclear close ($what) says we could not tell and reads again", async ({ setUp }) => {
    const user = userEvent.setup();
    const app = await open();
    setUp(app);
    const reads = requestsOf(app, "getLead").length;
    const opportunityReads = requestsOf(app, "getOpportunity").length;
    await openClose(user);
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Price too high");
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether the lead was closed.");
    expect(within(dialog()).getByRole("textbox", { name: /^Reason/ })).toHaveValue("Price too high");
    // The opportunity is not touched while the lead's own change is unclear.
    expect(requestsOf(app, "getOpportunity")).toHaveLength(opportunityReads);
    expect(requestsOf(app, "changeOpportunityStage")).toHaveLength(0);
    await waitFor(() => {
      expect(requestsOf(app, "getLead").length).toBeGreaterThan(reads);
    });
  });

  it("The_close_reason_never_appears_in_the_address_history_state_storage_keys_console_or_announcements", async () => {
    const spies = (["log", "info", "warn", "error", "debug"] as const).map((level) => vi.spyOn(console, level));
    const user = userEvent.setup();
    const app = await open();
    app.crm.state.leads.refuse.changeOpportunityStage = { status: 409, slug: "conflict" };
    await openClose(user);
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Sentinel reason 4471");
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    await screen.findByText("The lead is closed, but its opportunity is still open.");
    await appSettled();
    for (const spy of spies) {
      for (const call of spy.mock.calls) expect(JSON.stringify(call)).not.toContain("4471");
      spy.mockRestore();
    }
    const storage = [sessionStorage, localStorage].flatMap((s) => Object.keys(s).map((k) => `${k}=${s.getItem(k) ?? ""}`)).join("\n");
    expect(storage).not.toContain("4471");
    expect(app.location()).not.toContain("4471");
    expect(JSON.stringify(app.locationState() ?? null)).not.toContain("4471");
    expect(JSON.stringify(app.queryClient.getQueryCache().getAll().map((q) => q.queryKey))).not.toContain("4471");
    expect(JSON.stringify(app.queryClient.getMutationCache().getAll().map((m) => m.state.variables))).not.toContain("4471");
    for (const region of document.querySelectorAll('[role="status"], [role="alert"], [aria-live]')) expect(region.textContent).not.toContain("4471");
    expect(document.title).not.toContain("4471");
  });

  it("The_lead_page_never_keeps_or_shows_the_sensitive_fields", async () => {
    const app = await open();
    await appSettled();
    expect(app.crm.state.customers.customers[0]).toMatchObject(sensitiveFixture);
    const values = Object.values(sensitiveFixture);
    for (const value of values) expect(document.body.innerHTML).not.toContain(value);
    const cached = JSON.stringify(app.queryClient.getQueryCache().getAll().map((query) => query.state.data));
    expect(cached).not.toMatch(/ssnLast4|sensitiveRowVersion/);
    for (const value of values) expect(cached).not.toContain(value);
  });

  it("Assign_is_for_managers_only_a_salesperson_sees_none_and_reads_no_people_for_it", async () => {
    const app = await open();
    expect(within(leadPanel()).queryByRole("button", { name: /Assign|Reassign/ })).not.toBeInTheDocument();
    expect(app.crm.workRequests.filter((r) => r.operation === "listAssignablePeople")).toHaveLength(0);
  });

  it("Assign_lists_the_lead_s_store_people_with_the_current_person_and_sends_both", async () => {
    const user = userEvent.setup();
    const app = await open({
      stores: [manager],
      lead: leadDetail({ assignedUserId: riley.userId, assignedUserDisplayName: riley.displayName }),
      work: { people: { [storeKey]: [me, morgan] } },
    });
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    expect(dialog()).toHaveAccessibleName("Assign this lead");
    const salesperson = within(dialog()).getByRole("combobox", { name: /^Salesperson/ });
    expect(within(salesperson).getAllByRole("option").map((o) => o.textContent)).toEqual([
      "Dana Example (you)",
      "Morgan Example",
      "Riley Placeholder (no longer available)",
    ]);
    expect(salesperson).toHaveValue(riley.userId);
    expect(within(dialog()).getByRole("combobox", { name: "BDC agent" })).toHaveValue("");
    expect(dialog()).toHaveTextContent("The lead's open opportunity and open tasks go to them, unless someone else already has them.");
    await noAxeViolations();
    await user.selectOptions(salesperson, morgan.userId);
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "assignLead")[0]?.body).toEqual({ userId: morgan.userId, bdcUserId: null });
    expect(requestsOf(app, "assignLead")[0]?.ifMatch).toBe(`"${leadDetail().rowVersion}"`);
    expect(await screen.findAllByText("Lead assigned to Morgan Example.")).not.toHaveLength(0);
    await waitFor(() => {
      expect(fact("Assigned to")).toHaveTextContent("Morgan Example");
    });
    await waitFor(() => {
      expect(within(leadPanel()).getByRole("button", { name: "Reassign" })).toHaveFocus();
    });
  });

  it("Assigning_an_unassigned_lead_moves_its_opportunity_and_says_so", async () => {
    const user = userEvent.setup();
    const app = await open({
      stores: [manager],
      lead: leadDetail({ status: "New", assignedUserId: null, assignedUserDisplayName: null }),
      opportunities: [opportunityDetail({ salespersonId: null })],
      work: { people: { [storeKey]: [me, morgan] } },
    });
    expect(fact("Assigned to")).toHaveTextContent("Not assigned yet.");
    await user.click(within(leadPanel()).getByRole("button", { name: "Assign" }));
    const salesperson = within(dialog()).getByRole("combobox", { name: /^Salesperson/ });
    expect(salesperson).toHaveValue("");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    expect(within(dialog()).getByText("Choose who gets this lead.")).toBeInTheDocument();
    expect(salesperson).toHaveFocus();
    expect(requestsOf(app, "assignLead")).toHaveLength(0);
    await user.selectOptions(salesperson, morgan.userId);
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    expect(await screen.findAllByText("Lead assigned to Morgan Example. Its opportunity moved to them too.")).not.toHaveLength(0);
    expect(app.crm.state.leads.opportunities[0]?.salespersonId).toBe(morgan.userId);
    await waitFor(() => {
      expect(within(leadPanel()).getByRole("button", { name: "Reassign" })).toHaveFocus();
    });
  });

  it("An_untouched_assign_sends_nothing", async () => {
    const user = userEvent.setup();
    const app = await open({ stores: [manager], lead: leadDetail({ bdcUserId: morgan.userId }), work: { people: { [storeKey]: [me, morgan] } } });
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    expect(within(dialog()).getByRole("combobox", { name: "BDC agent" })).toHaveValue(morgan.userId);
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "assignLead")).toHaveLength(0);
    expect(within(leadPanel()).getByRole("button", { name: "Reassign" })).toHaveFocus();
  });

  it("Reassign_keeps_the_BDC_agent", async () => {
    const user = userEvent.setup();
    const app = await open({ stores: [manager], lead: leadDetail({ bdcUserId: morgan.userId }), work: { people: { [storeKey]: [me, morgan, riley] } } });
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: /^Salesperson/ }), riley.userId);
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "assignLead")[0]?.body).toEqual({ userId: riley.userId, bdcUserId: morgan.userId });
    expect(stored(app).bdcUserId).toBe(morgan.userId);
  });

  it("A_stale_assign_keeps_the_choice_and_after_Reload_leaves_the_colleague_s_BDC_agent", async () => {
    const user = userEvent.setup();
    const app = await open({ stores: [manager], work: { people: { [storeKey]: [me, morgan, riley] } } });
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: /^Salesperson/ }), riley.userId);
    changedBySomeoneElse(app, { bdcUserId: morgan.userId });
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    await noAxeViolations();
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(dialog()).getByRole("combobox", { name: "BDC agent" })).toHaveValue(morgan.userId);
    });
    expect(within(dialog()).getByRole("combobox", { name: /^Salesperson/ })).toHaveValue(riley.userId);
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "assignLead")[1]?.body).toEqual({ userId: riley.userId, bdcUserId: morgan.userId });
    expect(requestsOf(app, "assignLead")[1]?.ifMatch).toBe('"AAAAAAAAZZ1="');
    expect(stored(app).bdcUserId).toBe(morgan.userId);
  });

  // Task 13 review I2: a colleague's reassignment survives my Reload when I changed only the BDC agent.
  it("A_stale_assign_keeps_the_colleague_s_salesperson_when_only_the_BDC_agent_was_changed", async () => {
    const user = userEvent.setup();
    const app = await open({ stores: [manager], work: { people: { [storeKey]: [me, morgan, riley] } } });
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: "BDC agent" }), morgan.userId);
    changedBySomeoneElse(app, { assignedUserId: riley.userId, assignedUserDisplayName: riley.displayName });
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    const alert = await within(dialog()).findByRole("alert");
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(dialog()).getByRole("combobox", { name: /^Salesperson/ })).toHaveValue(riley.userId);
    });
    expect(within(dialog()).getByRole("combobox", { name: "BDC agent" })).toHaveValue(morgan.userId);
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "assignLead")[1]?.body).toEqual({ userId: riley.userId, bdcUserId: morgan.userId });
    expect(stored(app).assignedUserId).toBe(riley.userId);
    expect(stored(app).bdcUserId).toBe(morgan.userId);
  });

  // Task 13 review m1: both changed the salesperson: mine stays, a line names theirs.
  it("A_salesperson_both_changed_keeps_mine_and_names_the_colleague_s", async () => {
    const user = userEvent.setup();
    const app = await open({ stores: [manager], work: { people: { [storeKey]: [me, morgan, riley] } } });
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: /^Salesperson/ }), morgan.userId);
    changedBySomeoneElse(app, { assignedUserId: riley.userId, assignedUserDisplayName: riley.displayName });
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await user.click(within(await within(dialog()).findByRole("alert")).getByRole("button", { name: "Reload" }));
    const salesperson = within(dialog()).getByRole("combobox", { name: /^Salesperson/ });
    await waitFor(() => {
      expect(salesperson).toHaveAccessibleDescription("Someone else changed this to Riley Placeholder. Save keeps yours.");
    });
    expect(salesperson).toHaveValue(morgan.userId);
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "assignLead")[1]?.body).toEqual({ userId: morgan.userId, bdcUserId: null });
  });

  // Task 13 review m2: the Assign dialog closes after the lead was closed meanwhile: its button is gone, focus goes to the panel heading.
  it("An_assign_dialog_closed_after_the_lead_was_closed_meanwhile_puts_focus_on_the_lead_heading", async () => {
    const user = userEvent.setup();
    const app = await open({ stores: [manager], work: { people: { [storeKey]: [me, morgan, riley] } } });
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: /^Salesperson/ }), morgan.userId);
    changedBySomeoneElse(app, { status: "Lost" });
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await user.click(within(await within(dialog()).findByRole("alert")).getByRole("button", { name: "Reload" }));
    expect(await within(dialog()).findByText("This lead is now Lost. It can no longer be assigned here.")).toBeInTheDocument();
    await user.click(within(dialog()).getByRole("button", { name: "Cancel" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(within(leadPanel()).queryByRole("button", { name: /Assign|Reassign/ })).not.toBeInTheDocument();
    await waitFor(() => {
      expect(within(leadPanel()).getByRole("heading", { level: 2, name: "Lead" })).toHaveFocus();
    });
  });

  // Task 13 review m5: the people read fails.
  it("When_the_people_cannot_be_read_the_assign_dialog_offers_Try_again_and_the_BDC_agent_reads_Name_unavailable", async () => {
    const user = userEvent.setup();
    const app = await open({
      stores: [manager],
      lead: leadDetail({ bdcUserId: morgan.userId }),
      work: { people: { [storeKey]: [me, morgan] }, refuse: { listAssignablePeople: { status: 500, slug: "server-error", times: 50 } } },
    });
    await waitFor(() => {
      expect(fact("BDC agent")).toHaveTextContent("Name unavailable");
    });
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    const failed = await within(dialog()).findByRole("heading", { name: "The people at Example Motors could not be loaded" });
    expect(failed).toBeInTheDocument();
    await noAxeViolations();
    Reflect.deleteProperty(app.crm.state.work.refuse, "listAssignablePeople");
    const held = app.crm.hold("GET", "/api/crm/assignable-people");
    await user.click(within(dialog()).getByRole("button", { name: "Try again" }));
    await held.arrived;
    expect(await within(dialog()).findByRole("status", { name: "Loading the people at Example Motors" })).toBeInTheDocument();
    held.release();
    expect(await within(dialog()).findByRole("combobox", { name: /^Salesperson/ })).toBeInTheDocument();
    expect(app.crm.workRequests.filter((r) => r.operation === "listAssignablePeople").length).toBeGreaterThanOrEqual(2);
  });

  it("Assign_400_userId_names_the_person_and_reads_the_people_again", async () => {
    const user = userEvent.setup();
    const app = await open({ stores: [manager], work: { people: { [storeKey]: [me, morgan] } } });
    app.crm.state.leads.refuse.assignLead = { status: 400, slug: "validation-failed", extensions: { errors: { userId: "The user must be active." } } };
    const reads = app.crm.workRequests.filter((r) => r.operation === "listAssignablePeople").length;
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: /^Salesperson/ }), morgan.userId);
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    expect(await within(dialog()).findByText("Morgan Example can no longer be given leads at Example Motors. Choose someone else.")).toBeInTheDocument();
    expect(within(dialog()).getByRole("combobox", { name: /^Salesperson/ })).toHaveFocus();
    await waitFor(() => {
      expect(app.crm.workRequests.filter((r) => r.operation === "listAssignablePeople").length).toBeGreaterThan(reads);
    });
    await noAxeViolations();
  });

  it("Assign_400_bdcUserId_asks_for_another_or_none", async () => {
    const user = userEvent.setup();
    // Riley is the BDC agent but can no longer work leads here (not in the store's people): the server refuses the reassignment.
    const app = await open({ stores: [manager], lead: leadDetail({ bdcUserId: riley.userId }), work: { people: { [storeKey]: [me, morgan] } } });
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: /^Salesperson/ }), morgan.userId);
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    expect(await within(dialog()).findByText("The BDC agent can no longer work leads at Example Motors. Choose another or No BDC agent.")).toBeInTheDocument();
    const bdc = within(dialog()).getByRole("combobox", { name: "BDC agent" });
    expect(bdc).toHaveFocus();
    await user.selectOptions(bdc, "");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "assignLead")[1]?.body).toEqual({ userId: morgan.userId, bdcUserId: null });
  });

  it("An_unassigned_lead_tells_a_salesperson_a_manager_can_assign_it", async () => {
    await open({ lead: leadDetail({ assignedUserId: null, assignedUserDisplayName: null }) });
    expect(fact("Assigned to")).toHaveTextContent("Not assigned yet. A manager at Example Motors can assign it.");
  });

  it("Move_forward_offers_later_stages_and_sends_the_opportunity_s_own_If_Match", async () => {
    const user = userEvent.setup();
    const app = await open();
    const select = within(leadPanel()).getByRole("combobox", { name: "Move forward to" });
    expect(within(select).getAllByRole("option").map((o) => o.textContent)).toEqual(["Appointment set", "Showed", "Demo", "Write-up"]);
    expect(within(leadPanel()).getByText("A stage cannot be moved back.")).toBeInTheDocument();
    await user.selectOptions(select, "Demo");
    await user.click(within(leadPanel()).getByRole("button", { name: "Move" }));
    await waitFor(() => {
      expect(fact("Stage")).toHaveTextContent("Demo");
    });
    expect(requestsOf(app, "changeOpportunityStage")[0]?.body).toEqual({ stage: "Demo" });
    expect(requestsOf(app, "changeOpportunityStage")[0]?.ifMatch).toBe(`"${opportunityDetail().rowVersion}"`);
    expect(await screen.findAllByText("Opportunity moved to Demo.")).not.toHaveLength(0);
    await waitFor(() => {
      expect(within(leadPanel()).getByRole("combobox", { name: "Move forward to" })).toHaveFocus();
    });
    await noAxeViolations();
  });

  it("Moving_to_Write_up_leaves_no_move_and_focus_on_the_opportunity_heading", async () => {
    const user = userEvent.setup();
    await open({ opportunities: [opportunityDetail({ stage: "Demo" })] });
    await user.click(within(leadPanel()).getByRole("button", { name: "Move" }));
    await waitFor(() => {
      expect(fact("Stage")).toHaveTextContent("Write-up");
    });
    expect(within(leadPanel()).queryByRole("combobox", { name: "Move forward to" })).not.toBeInTheDocument();
    await waitFor(() => {
      expect(within(leadPanel()).getByRole("heading", { name: "Opportunity" })).toHaveFocus();
    });
  });

  it("A_stage_move_someone_else_beat_reads_again", async () => {
    const user = userEvent.setup();
    const app = await open();
    const opportunity = app.crm.state.leads.opportunities[0];
    if (opportunity !== undefined) Object.assign(opportunity, { stage: "Showed", rowVersion: "AAAAAAAAZZ3=" });
    await user.click(within(leadPanel()).getByRole("button", { name: "Move" }));
    const alert = await within(leadPanel()).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(fact("Stage")).toHaveTextContent("Showed");
    });
    expect(within(within(leadPanel()).getByRole("combobox", { name: "Move forward to" })).getAllByRole("option").map((o) => o.textContent)).toEqual([
      "Choose a stage",
      "Demo",
      "Write-up",
    ]);
  });

  // Task 13 review m4 and m2: a chosen stage someone else passed is cleared, a new choice is required, and focus goes to the choice.
  it("A_chosen_stage_someone_else_passed_is_cleared_and_must_be_chosen_again", async () => {
    const user = userEvent.setup();
    const app = await open();
    await user.selectOptions(within(leadPanel()).getByRole("combobox", { name: "Move forward to" }), "Showed");
    const opportunity = app.crm.state.leads.opportunities[0];
    if (opportunity !== undefined) Object.assign(opportunity, { stage: "Demo", rowVersion: "AAAAAAAAZZ3=" });
    await user.click(within(leadPanel()).getByRole("button", { name: "Move" }));
    await user.click(within(await within(leadPanel()).findByRole("alert")).getByRole("button", { name: "Reload" }));
    const select = await within(leadPanel()).findByRole("combobox", { name: "Move forward to" });
    await waitFor(() => {
      expect(select).toHaveValue("");
    });
    expect(within(select).getAllByRole("option").map((o) => o.textContent)).toEqual(["Choose a stage", "Write-up"]);
    expect(select).toHaveAccessibleDescription("The opportunity is now Demo. Choose again. A stage cannot be moved back.");
    await waitFor(() => {
      expect(select).toHaveFocus();
    });
    await noAxeViolations();
    await user.click(within(leadPanel()).getByRole("button", { name: "Move" }));
    expect(await within(leadPanel()).findByText("Choose the stage to move to.")).toBeInTheDocument();
    expect(select).toHaveFocus();
    expect(requestsOf(app, "changeOpportunityStage")).toHaveLength(1);
    await user.selectOptions(select, "Write-up");
    await user.click(within(leadPanel()).getByRole("button", { name: "Move" }));
    await waitFor(() => {
      expect(requestsOf(app, "changeOpportunityStage")[1]?.body).toEqual({ stage: "WriteUp" });
    });
  });

  it("After_a_stage_Reload_with_no_stage_left_focus_goes_to_the_Opportunity_heading", async () => {
    const user = userEvent.setup();
    const app = await open();
    const opportunity = app.crm.state.leads.opportunities[0];
    if (opportunity !== undefined) Object.assign(opportunity, { stage: "WriteUp", rowVersion: "AAAAAAAAZZ3=" });
    await user.click(within(leadPanel()).getByRole("button", { name: "Move" }));
    await user.click(within(await within(leadPanel()).findByRole("alert")).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(leadPanel()).getByRole("heading", { name: "Opportunity" })).toHaveFocus();
    });
    expect(within(leadPanel()).queryByRole("combobox", { name: "Move forward to" })).not.toBeInTheDocument();
  });

  it("After_a_logged_call_the_next_status_change_sends_the_new_version", async () => {
    const user = userEvent.setup();
    const app = await open({ lead: leadDetail({ status: "New" }) });
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    const after = stored(app).rowVersion;
    expect(after).not.toBe(leadDetail().rowVersion);
    await waitFor(() => {
      expect(fact("First response")).not.toHaveTextContent("No response yet");
    });
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as working" }));
    await waitFor(() => {
      expect(stored(app).status).toBe("Working");
    });
    expect(requestsOf(app, "changeLeadStatus")[0]?.ifMatch).toBe(`"${after}"`);
  });

  it("A_re_read_under_an_open_close_dialog_keeps_the_reason_and_answers_stale", async () => {
    const user = userEvent.setup();
    const app = await open({ work: { people: { [storeKey]: [me, morgan] } } });
    await openClose(user);
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Price too high");
    // A live update (Task 9) reads the lead again under the dialog: someone reassigned it.
    changedBySomeoneElse(app, { assignedUserId: morgan.userId, assignedUserDisplayName: morgan.displayName });
    await act(async () => {
      await app.queryClient.invalidateQueries({ queryKey: crmKeys.lead(leadOf(1).id) });
    });
    await waitFor(() => {
      expect(fact("Assigned to")).toHaveTextContent("Morgan Example");
    });
    expect(within(dialog()).getByRole("textbox", { name: /^Reason/ })).toHaveValue("Price too high");
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    expect(await within(dialog()).findByRole("alert")).toHaveTextContent("Someone else changed this record after you opened it.");
    expect(requestsOf(app, "changeLeadStatus")[0]?.ifMatch).toBe(`"${leadDetail().rowVersion}"`);
    expect(stored(app).status).toBe("Working");
  });

  it("A_lead_reader_without_customer_read_sees_the_facts_and_no_workspace", async () => {
    const app = await open({ stores: [crmStore({ ...exampleStore, roles: ["Custom"], permissions: ["lead.read", "lead.write"] })], lead: leadDetail({ status: "New" }) });
    expect(fact("Source")).toHaveTextContent("Example Cars Online");
    expect(screen.getByText("You cannot open this customer's details, so their conversation, tasks and appointments are not shown here.")).toBeInTheDocument();
    expect(screen.queryByRole("tab")).not.toBeInTheDocument();
    expect(within(leadPanel()).getByRole("button", { name: "Mark as working" })).toBeInTheDocument();
    // Closing also closes the opportunity, which this person cannot see: not offered.
    expect(within(leadPanel()).queryByRole("button", { name: "Close this lead" })).not.toBeInTheDocument();
    expect(app.crm.customerRequests).toHaveLength(0);
    await noAxeViolations();
  });

  // Final review B-I1: the sending job stamps the lead's first response (its version moves, no push says so). A lead write made from the
  // copy before the stamp is refused 412; when nothing the person sees changed, it is sent again once with the new version, silently.
  type Action = { what: string; lead: Parameters<typeof leadDetail>[0]; options: LeadPageOptions; write: "changeLeadStatus" | "assignLead"; act: (user: ReturnType<typeof userEvent.setup>) => Promise<void>; done: (app: App) => boolean };
  const stampActions: Action[] = [
    {
      what: "Mark as working",
      lead: { status: "New" },
      options: {},
      write: "changeLeadStatus",
      act: async (user) => {
        await user.click(within(leadPanel()).getByRole("button", { name: "Mark as working" }));
      },
      done: (app) => stored(app).status === "Working",
    },
    {
      what: "Mark as converted",
      lead: {},
      options: {},
      write: "changeLeadStatus",
      act: async (user) => {
        await user.click(within(leadPanel()).getByRole("button", { name: "Mark as converted" }));
        await user.click(within(dialog()).getByRole("button", { name: "Mark as converted" }));
      },
      done: (app) => stored(app).status === "Converted",
    },
    {
      what: "Close this lead",
      lead: {},
      options: {},
      write: "changeLeadStatus",
      act: async (user) => {
        await openClose(user);
        await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Bought elsewhere");
        await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
      },
      done: (app) => stored(app).status === "Lost",
    },
    {
      what: "Reassign",
      lead: {},
      options: { stores: [manager], work: { people: { [storeKey]: [me, morgan, riley] } } },
      write: "assignLead",
      act: async (user) => {
        await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
        await user.selectOptions(within(dialog()).getByRole("combobox", { name: /^Salesperson/ }), riley.userId);
        await user.click(within(dialog()).getByRole("button", { name: "Save" }));
      },
      done: (app) => stored(app).assignedUserId === riley.userId,
    },
  ];

  it.each(stampActions)("$what, after the first response was stamped, is sent again once with the new version and says nothing", async ({ lead, options, write, act: run, done }) => {
    const user = userEvent.setup();
    const app = await open({ ...options, lead: leadDetail(lead) });
    // The job runs after the page read the lead: only the first response and the version move.
    recordFirstResponse(app.crm.state.leads, leadOf(1).id, "2026-12-18T15:00:05Z");
    const stamped = stored(app).rowVersion;
    await run(user);
    await waitFor(() => {
      expect(done(app)).toBe(true);
    });
    await appSettled();
    expect(screen.queryByText("Someone else changed this record after you opened it.")).not.toBeInTheDocument();
    expect(requestsOf(app, write).map((r) => r.ifMatch)).toEqual([`"${leadDetail().rowVersion}"`, `"${stamped}"`]);
    expect(requestsOf(app, write)[1]?.body).toEqual(requestsOf(app, write)[0]?.body);
  });

  it("A_colleague_s_change_beside_the_first_response_stamp_still_shows_the_banner_and_sends_once", async () => {
    const user = userEvent.setup();
    const app = await open({ lead: leadDetail({ status: "New" }), work: { people: { [storeKey]: [me, morgan] } } });
    recordFirstResponse(app.crm.state.leads, leadOf(1).id, "2026-12-18T15:00:05Z");
    changedBySomeoneElse(app, { assignedUserId: morgan.userId, assignedUserDisplayName: morgan.displayName });
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as working" }));
    expect(await within(leadPanel()).findByRole("alert")).toHaveTextContent("Someone else changed this record after you opened it.");
    await appSettled();
    expect(requestsOf(app, "changeLeadStatus")).toHaveLength(1);
    expect(stored(app).status).toBe("New");
  });

  it("A_colleague_s_status_change_beside_the_stamp_in_the_close_dialog_still_shows_the_banner", async () => {
    const user = userEvent.setup();
    const app = await open();
    await openClose(user);
    await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Bought elsewhere");
    recordFirstResponse(app.crm.state.leads, leadOf(1).id, "2026-12-18T15:00:05Z");
    changedBySomeoneElse(app, { bdcUserId: morgan.userId });
    await user.click(within(dialog()).getByRole("button", { name: "Close the lead" }));
    expect(await within(dialog()).findByRole("alert")).toHaveTextContent("Someone else changed this record after you opened it.");
    await appSettled();
    expect(requestsOf(app, "changeLeadStatus")).toHaveLength(1);
  });

  it("When_the_one_resend_is_refused_412_too_the_banner_shows_and_nothing_more_is_sent", async () => {
    const user = userEvent.setup();
    const app = await open({ lead: leadDetail({ status: "New" }) });
    recordFirstResponse(app.crm.state.leads, leadOf(1).id, "2026-12-18T15:00:05Z");
    // Each of the next two writes finds the version moved again first (only the version: nothing the person sees).
    app.crm.state.leads.staleOn.push("changeLeadStatus", "changeLeadStatus");
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as working" }));
    expect(await within(leadPanel()).findByRole("alert")).toHaveTextContent("Someone else changed this record after you opened it.");
    await appSettled();
    expect(requestsOf(app, "changeLeadStatus")).toHaveLength(2);
    expect(stored(app).status).toBe("New");
    await noAxeViolations();
  });

  it("An_unclear_answer_to_the_resend_is_said_as_unclear", async () => {
    const user = userEvent.setup();
    const app = await open({ lead: leadDetail({ status: "New" }) });
    recordFirstResponse(app.crm.state.leads, leadOf(1).id, "2026-12-18T15:00:05Z");
    // The read after the 412 is held: meanwhile the next write is set to get no answer.
    const held = app.crm.hold("GET", `/api/leads/${leadOf(1).id}`);
    await user.click(within(leadPanel()).getByRole("button", { name: "Mark as working" }));
    await held.arrived;
    app.crm.state.leads.dropOn.push("changeLeadStatus");
    held.release();
    const alert = await within(leadPanel()).findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell");
    expect(alert).not.toHaveTextContent("Someone else changed");
    expect(requestsOf(app, "changeLeadStatus")).toHaveLength(2);
  });

  // Final review B Minor 1: the server moves the open opportunity with the lead, so its version moves: the page reads it again.
  it("After_assigning_the_opportunity_is_read_again_so_Move_sends_its_new_version", async () => {
    const user = userEvent.setup();
    const app = await open({ stores: [manager], work: { people: { [storeKey]: [me, morgan, riley] } } });
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: /^Salesperson/ }), riley.userId);
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    const moved = app.crm.state.leads.opportunities[0]?.rowVersion;
    expect(moved).not.toBe(opportunityDetail().rowVersion);
    await waitFor(() => {
      expect(requestsOf(app, "getOpportunity").length).toBeGreaterThan(1);
    });
    await appSettled();
    await user.selectOptions(within(leadPanel()).getByRole("combobox", { name: "Move forward to" }), "Demo");
    await user.click(within(leadPanel()).getByRole("button", { name: "Move" }));
    await waitFor(() => {
      expect(fact("Stage")).toHaveTextContent("Demo");
    });
    expect(requestsOf(app, "changeOpportunityStage")[0]?.ifMatch).toBe(`"${String(moved)}"`);
  });

  // Final review B Minor 5: a choice made while the Reload read runs is kept (the merge reads the form as it is when the read returns).
  it("A_choice_made_while_the_assign_Reload_reads_is_kept", async () => {
    const user = userEvent.setup();
    const app = await open({ stores: [manager], work: { people: { [storeKey]: [me, morgan, riley] } } });
    await user.click(within(leadPanel()).getByRole("button", { name: "Reassign" }));
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: /^Salesperson/ }), riley.userId);
    changedBySomeoneElse(app, { bdcUserId: morgan.userId });
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    const alert = await within(dialog()).findByRole("alert");
    const held = app.crm.hold("GET", `/api/leads/${leadOf(1).id}`);
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await held.arrived;
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: /^Salesperson/ }), morgan.userId);
    held.release();
    await waitFor(() => {
      expect(within(dialog()).getByRole("combobox", { name: "BDC agent" })).toHaveValue(morgan.userId);
    });
    expect(within(dialog()).getByRole("combobox", { name: /^Salesperson/ })).toHaveValue(morgan.userId);
  });

  // Final review B Minor 7: the Details tab of a lead at another store says its dates on that store's clock, as the rest of the page.
  it("The_Details_tab_dates_are_on_the_lead_s_store_clock", async () => {
    const user = userEvent.setup();
    const westBay = crmStore({ ...bayPacific, name: "West Bay Motors", permissions: salespersonCodes });
    const harborWriter = crmStore({ ...harbor });
    const lead = leadDetail({ rooftopId: westBay.rooftopId });
    const opportunities = [opportunityDetail({ rooftopId: westBay.rooftopId })];
    // 1:30 AM on 17 Dec in Eastern Time (the selected store) is 10:30 PM on 16 Dec in Pacific Time (the lead's store).
    const customer = leadCustomer(lead, opportunities, {
      phones: [phonePoint(1, { consents: [consent("Sms", "OptIn", "2026-12-17T06:30:00Z")] })],
      emails: workspaceCustomer().emails,
    });
    await open({ stores: [harborWriter, westBay], lead, opportunities, customer });
    await user.click(screen.getByRole("tab", { name: "Details" }));
    const details = await screen.findByRole("tabpanel", { name: "Details" });
    expect(within(details).getByText(/Agreed to texts on 16 Dec 2026/)).toBeInTheDocument();
    expect(within(details).queryByText(/Agreed to texts on 17 Dec 2026/)).not.toBeInTheDocument();
  });
});
