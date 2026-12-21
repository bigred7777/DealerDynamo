import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { crmStore, exampleStore } from "../../../test/fixtures/crm";
import {
  bayPacific,
  bayReadOnly,
  colleague,
  customerAppointment,
  customerTask,
  exampleManager,
  exampleReadOnly,
  leadOf,
  me,
  openWork,
  openWorkspace,
  workspaceCustomer,
} from "../../../test/crmWorkspace";
import { appSettled } from "../../../test/settled";

const tasks = () => screen.getByRole("region", { name: "Tasks" });
const appointments = () => screen.getByRole("region", { name: "Appointments" });
const taskRow = (title: string) => within(tasks()).getByRole("heading", { level: 3, name: title }).closest("li") as HTMLElement;
const taskTitles = () => within(within(tasks()).getByRole("list", { name: "Open tasks" })).getAllByRole("heading", { level: 3 }).map((h) => h.textContent);
const appointmentRows = (list: string) => within(within(appointments()).getByRole("list", { name: list })).getAllByRole("listitem");
const customersOnly = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read", "customer.write"] });
const exampleWriter = crmStore({ ...exampleStore });
const bayLead = leadOf(2, { rooftopId: bayReadOnly.rooftopId });
const exampleLead = leadOf(1);

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

describe("Tasks and appointments tab", () => {
  it("The_tab_sits_between_History_and_Details", async () => {
    await openWorkspace();
    expect(screen.getAllByRole("tab").map((t) => t.textContent)).toEqual(["History", "Tasks and appointments", "Details"]);
  });

  it("A_customers_only_person_sees_no_tasks_or_appointments_panel", async () => {
    const app = await openWorkspace({ stores: [customersOnly], work: { tasks: [customerTask(1)], appointments: [customerAppointment(1)] } });
    expect(screen.getAllByRole("tab").map((t) => t.textContent)).toEqual(["History", "Details"]);
    expect(screen.queryByRole("region", { name: "Tasks" })).not.toBeInTheDocument();
    expect(app.crm.workRequests.filter((r) => r.operation === "listTasks" || r.operation === "listAppointments")).toHaveLength(0);
  });

  it("Open_tasks_soonest_first_with_overdue_marked", async () => {
    const app = await openWork({
      work: {
        tasks: [
          customerTask(1, { title: "Due later", dueAt: "2026-12-20T14:00:00Z" }),
          customerTask(2, { title: "Due today", dueAt: "2026-12-18T21:00:00Z", priority: "High", type: "Sms" }),
          customerTask(3, { title: "Due yesterday", dueAt: "2026-12-17T22:00:00Z" }),
          customerTask(4, { title: "Done already", status: "Completed", completedAt: "2026-12-17T15:00:00Z" }),
        ],
      },
    });
    expect(taskTitles()).toEqual(["Due yesterday", "Due today", "Due later"]);
    expect(taskRow("Due yesterday")).toHaveTextContent("Overdue: due 17 Dec 2026, 5:00 PM");
    expect(taskRow("Due today")).toHaveTextContent("Due today at 4:00 PM");
    expect(taskRow("Due today")).toHaveTextContent("High priority");
    expect(taskRow("Due today")).toHaveTextContent("Text");
    expect(taskRow("Due later")).toHaveTextContent("Due 20 Dec 2026, 9:00 AM");
    expect(taskRow("Due later")).toHaveTextContent("For you");
    expect(within(tasks()).queryByText("Done already")).not.toBeInTheDocument();
    const read = app.crm.workRequests.find((r) => r.operation === "listTasks");
    expect(read?.query).toEqual({ customerId: workspaceCustomer().id, status: "Open", pageSize: "100" });
    await noAxeViolations();
  });

  it("Done_tasks_are_hidden_until_asked", async () => {
    const user = userEvent.setup();
    await openWork({
      work: {
        tasks: [
          customerTask(1, { title: "Still open" }),
          customerTask(2, { title: "Done already", status: "Completed", completedAt: "2026-12-17T15:00:00Z" }),
          customerTask(3, { title: "Called off", status: "Cancelled" }),
        ],
      },
    });
    const show = within(tasks()).getByRole("button", { name: "Show completed and cancelled tasks" });
    expect(show).toHaveAttribute("aria-expanded", "false");
    await user.click(show);
    const done = await within(tasks()).findByRole("list", { name: "Completed and cancelled" });
    expect(within(done).getAllByRole("heading", { level: 3 }).map((h) => h.textContent)).toEqual(["Done already", "Called off"]);
    expect(within(done).getAllByRole("listitem")[0]).toHaveTextContent("Completed 17 Dec 2026, 10:00 AM");
    expect(within(done).getAllByRole("listitem")[1]).toHaveTextContent("Cancelled");
    expect(within(done).queryByRole("button", { name: "Complete" })).not.toBeInTheDocument();
    expect(within(tasks()).getByRole("button", { name: "Hide completed and cancelled tasks" })).toHaveAttribute("aria-expanded", "true");
    await noAxeViolations();
  });

  it("A_salesperson_is_told_only_their_tasks_are_listed", async () => {
    await openWork({ work: { tasks: [customerTask(1, { assignedUserId: colleague.userId, assignedUserDisplayName: colleague.displayName })] } });
    expect(tasks()).toHaveTextContent("You have no open tasks for this customer.");
    expect(tasks()).toHaveTextContent("Only your tasks are listed.");
    expect(appointments()).toHaveTextContent("No appointments for this customer.");
    await noAxeViolations();
  });

  it("A_manager_sees_everyone_s_tasks", async () => {
    await openWork({
      stores: [exampleManager],
      work: { tasks: [customerTask(1, { title: "Colleague's task", assignedUserId: colleague.userId, assignedUserDisplayName: "Name unavailable" })] },
    });
    expect(taskRow("Colleague's task")).toHaveTextContent("For Name unavailable");
    expect(tasks()).not.toHaveTextContent("Only your tasks are listed.");
    expect(within(taskRow("Colleague's task")).getByRole("button", { name: "Complete" })).toBeInTheDocument();
  });

  it("A_manager_with_no_open_tasks_reads_the_plain_empty_line", async () => {
    await openWork({ stores: [exampleManager] });
    expect(tasks()).toHaveTextContent("No open tasks for this customer.");
  });

  it("A_manager_at_one_of_two_lead_stores_reads_the_own_tasks_wording", async () => {
    // lead.assign at Example Motors only, lead.read at Bay Motors too: other people's tasks at Bay are not listed (the server's rule).
    await openWork({ stores: [exampleManager, crmStore({ ...bayPacific, permissions: ["customer.read", "lead.read", "lead.write"] })] });
    expect(tasks()).toHaveTextContent("Only your tasks are listed.");
    expect(tasks()).not.toHaveTextContent("No open tasks for this customer.");
  });

  it("a lead.read-only person sees tasks and appointments but no Add task, Complete, Cancel, Book appointment, Reschedule or status action", async () => {
    await openWork({
      stores: [exampleReadOnly],
      customer: workspaceCustomer({ leads: [exampleLead] }),
      work: { tasks: [customerTask(1, { title: "On the lead", leadId: exampleLead.id })], appointments: [customerAppointment(1)] },
    });
    expect(taskRow("On the lead")).toBeInTheDocument();
    expect(appointmentRows("Today and later")).toHaveLength(1);
    for (const name of ["Add task", "Complete", "Cancel task", "Book appointment", "Reschedule", "Confirm", "Showed", "No-show", "Cancel appointment"]) {
      expect(screen.queryByRole("button", { name })).not.toBeInTheDocument();
    }
    await noAxeViolations();
  });

  it("Task_controls_follow_the_task_s_own_store", async () => {
    // Bay Motors (read only) is first by name, so it is the store acted for; Example Motors is where the person may write.
    await openWork({
      stores: [exampleWriter, bayReadOnly],
      customer: workspaceCustomer({ leads: [exampleLead, bayLead] }),
      work: {
        tasks: [
          customerTask(1, { title: "On the Bay lead", leadId: bayLead.id }),
          customerTask(2, { title: "On the Example lead", leadId: exampleLead.id }),
          customerTask(3, { title: "On the customer" }),
        ],
      },
    });
    expect(within(tasks()).queryByRole("button", { name: "Add task" })).not.toBeInTheDocument();
    expect(within(taskRow("On the Bay lead")).queryByRole("button", { name: "Complete" })).not.toBeInTheDocument();
    expect(within(taskRow("On the Bay lead")).queryByRole("button", { name: "Cancel task" })).not.toBeInTheDocument();
    expect(within(taskRow("On the Example lead")).getByRole("button", { name: "Complete" })).toBeInTheDocument();
    expect(within(taskRow("On the customer")).getByRole("button", { name: "Cancel task" })).toBeInTheDocument();
  });

  it("Someone_else_s_task_needs_lead_assign_at_its_store", async () => {
    const manager = crmStore({ ...bayReadOnly, permissions: ["customer.read", "lead.read", "lead.assign"] });
    await openWork({
      stores: [exampleWriter, manager],
      customer: workspaceCustomer({ leads: [exampleLead, bayLead] }),
      work: { tasks: [customerTask(1, { title: "Colleague on Bay", leadId: bayLead.id, assignedUserId: colleague.userId, assignedUserDisplayName: colleague.displayName })] },
    });
    // Seen as a manager at Bay, but lead.write is missing there: nothing to press.
    expect(taskRow("Colleague on Bay")).toHaveTextContent("For Morgan Example");
    expect(within(taskRow("Colleague on Bay")).queryByRole("button", { name: "Complete" })).not.toBeInTheDocument();
  });

  it("Task_due_times_are_in_the_acting_store_s_zone", async () => {
    await openWork({ stores: [bayPacific], customer: workspaceCustomer({ leads: [] }), work: { tasks: [customerTask(1, { title: "Due", dueAt: "2026-12-18T21:00:00Z" })] } });
    expect(taskRow("Due")).toHaveTextContent("Due today at 1:00 PM");
  });

  it("Appointment_times_are_in_their_own_store_s_zone_with_its_name", async () => {
    await openWork({
      stores: [exampleWriter, bayPacific],
      work: {
        appointments: [
          customerAppointment(1, { rooftopId: bayPacific.rooftopId, scheduledStart: "2026-12-19T19:00:00Z", scheduledEnd: "2026-12-19T20:00:00Z" }),
          customerAppointment(2, { scheduledStart: "2026-12-19T21:00:00Z", scheduledEnd: "2026-12-19T21:30:00Z", reminderDueAt: null }),
        ],
      },
    });
    // Bay Motors (Pacific) is the store acted for: the page reads in Pacific Time, so the Eastern row names its zone (I3), although
    // Eastern is the viewer's own.
    const [atBay, atExample] = appointmentRows("Today and later") as [HTMLElement, HTMLElement];
    expect(atBay).toHaveTextContent("19 Dec 2026, 11:00 AM to 12:00 PM");
    expect(atBay).not.toHaveTextContent("Pacific Time");
    expect(atBay).toHaveTextContent("At Bay Motors");
    expect(atExample).toHaveTextContent("19 Dec 2026, 4:00 PM to 4:30 PM (Eastern Time)");
    expect(atExample).toHaveTextContent("At Example Motors");
    await noAxeViolations();
  });

  it("A_row_in_the_viewer_s_zone_names_it_when_the_workspace_reads_another_zone", async () => {
    // A Pacific viewer acting for Example Motors (Eastern): the page's times read in Eastern, so a Pacific row must say Pacific.
    const westBay = crmStore({ ...bayPacific, name: "West Bay Motors" });
    await openWork({
      viewerZone: "America/Los_Angeles",
      stores: [exampleWriter, westBay],
      work: { appointments: [customerAppointment(1, { rooftopId: westBay.rooftopId })] },
    });
    expect(screen.getByText("Times are in Eastern Time, the store's time zone.")).toBeInTheDocument();
    const [atBay] = appointmentRows("Today and later") as [HTMLElement];
    expect(atBay).toHaveTextContent("19 Dec 2026, 11:00 AM to 12:00 PM (Pacific Time)");
    expect(atBay).toHaveTextContent("Reminder planned for 18 Dec 2026, 11:00 AM (Pacific Time)");
  });

  it("Upcoming_and_past_appointments_with_type_person_status_and_reminder", async () => {
    const user = userEvent.setup();
    const app = await openWork({
      work: {
        appointments: [
          customerAppointment(1, { notes: "Bring the trade-in title." }),
          customerAppointment(2, { scheduledStart: "2026-12-18T14:00:00Z", scheduledEnd: "2026-12-18T15:00:00Z", status: "Confirmed", reminderDueAt: null, reminderSentAt: "2026-12-17T14:00:00Z", userId: null, userDisplayName: null }),
          customerAppointment(3, { scheduledStart: "2026-12-16T15:00:00Z", scheduledEnd: "2026-12-16T16:00:00Z", status: "Showed", type: "Delivery", reminderDueAt: null }),
          customerAppointment(4, { scheduledStart: "2026-12-10T15:00:00Z", scheduledEnd: "2026-12-10T16:00:00Z", status: "NoShow", reminderDueAt: null }),
        ],
      },
    });
    const [today, tomorrow] = appointmentRows("Today and later") as [HTMLElement, HTMLElement];
    expect(today).toHaveTextContent("18 Dec 2026, 9:00 AM to 10:00 AM");
    expect(today).toHaveTextContent("Confirmed");
    expect(today).toHaveTextContent("With no one yet");
    expect(today).toHaveTextContent("Reminder sent");
    expect(tomorrow).toHaveTextContent("Sales");
    expect(tomorrow).toHaveTextContent("With Dana Example");
    expect(tomorrow).toHaveTextContent("Reminder planned for 18 Dec 2026, 2:00 PM");
    expect(tomorrow).toHaveTextContent("Bring the trade-in title.");
    expect(within(appointments()).queryByRole("list", { name: "Past appointments" })).not.toBeInTheDocument();
    const reads = app.crm.workRequests.filter((r) => r.operation === "listAppointments");
    // Today and later, then the past (read at once, so the panel knows whether the customer has any appointment at all).
    expect(reads).toHaveLength(2);
    expect(reads.map((r) => r.query)).toEqual(
      expect.arrayContaining([
        { customerId: workspaceCustomer().id, from: "2026-12-18T05:00:00.000Z", page: "1", pageSize: "100" },
        { customerId: workspaceCustomer().id, to: "2026-12-18T05:00:00.000Z", page: "1", pageSize: "100" },
      ]),
    );
    await user.click(within(appointments()).getByRole("button", { name: "Show past appointments" }));
    const past = await within(appointments()).findByRole("list", { name: "Past appointments" });
    const rows = within(past).getAllByRole("listitem");
    expect(rows[0]).toHaveTextContent("16 Dec 2026");
    expect(rows[0]).toHaveTextContent("Showed");
    expect(rows[0]).toHaveTextContent("Delivery");
    expect(rows[1]).toHaveTextContent("No show");
    await noAxeViolations();
  });

  it("Past_appointments_page_newest_first", async () => {
    const user = userEvent.setup();
    const past = Array.from({ length: 12 }, (_, i) =>
      customerAppointment(10 + i, {
        scheduledStart: new Date(Date.UTC(2026, 10, 1 + i, 15)).toISOString(),
        scheduledEnd: new Date(Date.UTC(2026, 10, 1 + i, 16)).toISOString(),
        status: "Showed",
        reminderDueAt: null,
      }),
    );
    await openWork({ work: { appointments: past } });
    await user.click(within(appointments()).getByRole("button", { name: "Show past appointments" }));
    const list = await within(appointments()).findByRole("list", { name: "Past appointments" });
    expect(within(list).getAllByRole("listitem")).toHaveLength(10);
    expect(within(list).getAllByRole("listitem")[0]).toHaveTextContent("12 Nov 2026");
    await user.click(within(appointments()).getByRole("button", { name: /Next/ }));
    await waitFor(() => {
      expect(within(within(appointments()).getByRole("list", { name: "Past appointments" })).getAllByRole("listitem")).toHaveLength(2);
    });
    expect(within(within(appointments()).getByRole("list", { name: "Past appointments" })).getAllByRole("listitem")[1]).toHaveTextContent("1 Nov 2026");
  });

  it("Appointments_at_stores_the_person_cannot_read_are_absent", async () => {
    await openWork({ work: { appointments: [customerAppointment(1, { rooftopId: "00000000-0000-4000-8000-0000000000c9" })] } });
    expect(appointments()).toHaveTextContent("No appointments for this customer.");
    expect(appointments()).not.toHaveTextContent(/store you cannot/);
  });

  it("Loading_and_failed_lists_say_so_and_Try_again_reads_again", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({ work: { tasks: [customerTask(1, { title: "Back again" })], refuse: { listTasks: { status: 500, slug: "internal-error", times: 3 } } } });
    const held = app.crm.hold("GET", "/api/appointments");
    await user.click(screen.getByRole("tab", { name: "Tasks and appointments" }));
    expect(await within(appointments()).findByText("Loading the appointments")).toBeInTheDocument();
    expect(await within(tasks()).findByText("The tasks could not be loaded")).toBeInTheDocument();
    // A read is held on purpose, so the page is checked without waiting for it to settle.
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    await user.click(within(tasks()).getByRole("button", { name: "Try again" }));
    expect(await within(tasks()).findByRole("heading", { level: 3, name: "Back again" })).toBeInTheDocument();
  });

  it("A_store_switch_keeps_the_lists_and_moves_Add_and_Book_to_the_new_store_s_rights", async () => {
    const user = userEvent.setup();
    await openWork({ stores: [exampleWriter, crmStore({ ...bayReadOnly })], work: { tasks: [customerTask(1, { title: "Mine" })] } });
    expect(within(tasks()).queryByRole("button", { name: "Add task" })).not.toBeInTheDocument();
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Example Motors");
    expect(await within(tasks()).findByRole("button", { name: "Add task" })).toBeInTheDocument();
    expect(within(appointments()).getByRole("button", { name: "Book appointment" })).toBeInTheDocument();
    expect(taskRow("Mine")).toBeInTheDocument();
    expect(me.userId).toBeTruthy();
  });

  // Task 15 review I1, the same pattern here: a past appointment moved into "Today and later" keeps its dialog.
  it("A_past_appointment_moved_to_a_later_day_keeps_its_dialog_and_what_was_typed", async () => {
    const user = userEvent.setup();
    const app = await openWork({
      work: { appointments: [customerAppointment(5, { scheduledStart: "2026-12-17T15:00:00Z", scheduledEnd: "2026-12-17T16:00:00Z", reminderDueAt: null })] },
    });
    await user.click(within(appointments()).getByRole("button", { name: "Show past appointments" }));
    const [pastRow] = appointmentRows("Past appointments") as [HTMLElement];
    await user.click(within(pastRow).getByRole("button", { name: "Reschedule" }));
    const dialog = () => screen.getByRole("dialog");
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Ask about the trade");
    const stored = app.crm.state.work.appointments[0];
    if (stored === undefined) throw new Error("no appointment");
    stored.scheduledStart = "2026-12-21T15:00:00.000Z";
    stored.scheduledEnd = "2026-12-21T16:00:00.000Z";
    stored.rowVersion = "AAAAAAAAMOVE=";
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await user.click(await within(dialog()).findByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(appointmentRows("Today and later")).toHaveLength(1);
    });
    expect(dialog()).toHaveAccessibleName("Reschedule the appointment");
    expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Ask about the trade");
    // Task 16 review I2: the dialog says where it went (its day, and the list it moved into).
    expect(within(dialog()).getByText("This appointment is now on Monday, 21 Dec 2026, under Today and later.")).toBeInTheDocument();
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    const sent = app.crm.workRequests.filter((r) => r.operation === "updateAppointment").at(-1);
    expect(sent?.body).toEqual({ notes: "Ask about the trade" });
    const [moved] = appointmentRows("Today and later") as [HTMLElement];
    expect(within(moved).getByRole("heading", { level: 3 })).toHaveFocus();
  });

  // Task 16 review I1 and I2 in the workspace: a past appointment someone moved to a later day, its No-show dialog held open.
  it("A_held_No_show_dialog_says_where_the_appointment_went_and_offers_no_Yes_once_it_starts_later", async () => {
    const user = userEvent.setup();
    const app = await openWork({
      work: { appointments: [customerAppointment(5, { scheduledStart: "2026-12-17T15:00:00Z", scheduledEnd: "2026-12-17T16:00:00Z", reminderDueAt: null })] },
    });
    await user.click(within(appointments()).getByRole("button", { name: "Show past appointments" }));
    const [pastRow] = appointmentRows("Past appointments") as [HTMLElement];
    await user.click(within(pastRow).getByRole("button", { name: "No-show" }));
    const dialog = () => screen.getByRole("dialog");
    const stored = app.crm.state.work.appointments[0];
    if (stored === undefined) throw new Error("no appointment");
    stored.scheduledStart = "2026-12-21T15:00:00.000Z";
    stored.scheduledEnd = "2026-12-21T16:00:00.000Z";
    stored.rowVersion = "AAAAAAAAMOVE=";
    await user.click(within(dialog()).getByRole("button", { name: "Mark as no-show" }));
    await user.click(await within(dialog()).findByRole("button", { name: "Reload" }));
    expect(await within(dialog()).findByText("This appointment is now on Monday, 21 Dec 2026, under Today and later.")).toBeInTheDocument();
    expect(
      within(dialog()).getByText("This appointment now starts on Monday, 21 Dec 2026 at 10:00 AM, so it cannot be marked as a no-show yet."),
    ).toBeInTheDocument();
    expect(within(dialog()).queryByRole("button", { name: "Mark as no-show" })).not.toBeInTheDocument();
    await noAxeViolations();
    expect(app.crm.workRequests.filter((r) => r.operation === "changeAppointmentStatus")).toHaveLength(1);
    expect(stored.status).toBe("Scheduled");
  });

  // I2: a move inside the same list still says the new day; a change that moves nothing says nothing.
  it("A_held_Cancel_dialog_says_the_new_day_when_it_moved_within_Today_and_later_and_nothing_when_only_the_notes_changed", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(6)] } });
    const [row] = appointmentRows("Today and later") as [HTMLElement];
    await user.click(within(row).getByRole("button", { name: "Cancel appointment" }));
    const dialog = () => screen.getByRole("dialog");
    const stored = app.crm.state.work.appointments[0];
    if (stored === undefined) throw new Error("no appointment");
    stored.notes = "Bring the spare key";
    stored.rowVersion = "AAAAAAAANOTE=";
    await user.click(within(dialog()).getByRole("button", { name: "Cancel appointment" }));
    await user.click(await within(dialog()).findByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(dialog()).queryByRole("button", { name: "Reload" })).not.toBeInTheDocument();
    });
    expect(within(dialog()).queryByText(/^This appointment is now/)).not.toBeInTheDocument();
    stored.scheduledStart = "2026-12-22T15:00:00.000Z";
    stored.scheduledEnd = "2026-12-22T16:00:00.000Z";
    stored.rowVersion = "AAAAAAAAMOVE=";
    await user.click(within(dialog()).getByRole("button", { name: "Cancel appointment" }));
    await user.click(await within(dialog()).findByRole("button", { name: "Reload" }));
    expect(await within(dialog()).findByText("This appointment is now on Tuesday, 22 Dec 2026, under Today and later.")).toBeInTheDocument();
    expect(within(dialog()).getByRole("button", { name: "Cancel appointment" })).toBeInTheDocument();
  });
});
