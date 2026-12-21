import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { crmStore, exampleStore } from "../../../test/fixtures/crm";
import { bayReadOnly, colleague, customerAppointment, exampleManager, me, openWork, workspaceCustomerId, workspaceStoreId } from "../../../test/crmWorkspace";
import { appSettled } from "../../../test/settled";
import { crmKeys } from "../crmKeys";

const appointments = () => screen.getByRole("region", { name: "Appointments" });
const dialog = () => screen.getByRole("dialog");
const rows = (list = "Today and later") => within(within(appointments()).getByRole("list", { name: list })).getAllByRole("listitem");
const row = (n = 0) => rows()[n] as HTMLElement;
type App = Awaited<ReturnType<typeof openWork>>;
const requestsOf = (app: App, operation: string) => app.crm.workRequests.filter((r) => r.operation === operation);
const storeKey = workspaceStoreId.toLowerCase();
/** An appointment that started at 9:30 AM Eastern on 18 Dec 2026 (the clock reads 10:00 AM): every status action is offered. */
const started = (n: number, overrides: Parameters<typeof customerAppointment>[1] = {}) =>
  customerAppointment(n, { scheduledStart: "2026-12-18T14:30:00Z", scheduledEnd: "2026-12-18T15:30:00Z", ...overrides });

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

async function openBook(user: ReturnType<typeof userEvent.setup>) {
  await user.click(within(appointments()).getByRole("button", { name: "Book appointment" }));
  await within(dialog()).findByRole("combobox", { name: "With whom" });
  await waitFor(() => {
    expect(within(dialog()).getByRole("combobox", { name: "With whom" })).toHaveValue(me.userId);
  });
}

function setStart(day: string, time: string) {
  fireEvent.change(within(dialog()).getByLabelText("Day (required)"), { target: { value: day } });
  fireEvent.change(within(dialog()).getByLabelText("Start time (required)"), { target: { value: time } });
}

describe("Appointment dialogs", () => {
  it("Book_an_appointment_at_the_acting_store", async () => {
    const user = userEvent.setup();
    const app = await openWork({ viewerZone: "America/Los_Angeles", work: { people: { [storeKey]: [me, colleague] } } });
    await openBook(user);
    expect(dialog()).toHaveAccessibleName("Book an appointment");
    expect(dialog()).toHaveTextContent("At Example Motors. Times are in Eastern Time.");
    // Said before saving: the reminder the server sends, and what booking a sales appointment changes.
    expect(dialog()).toHaveTextContent(
      "Before the appointment the customer gets a reminder: a text if they agreed to texts, otherwise an email unless they asked not to get emails. An appointment booked too close to its start gets none.",
    );
    expect(dialog()).toHaveTextContent("This moves the customer's open opportunity at Example Motors to Appointment set.");
    expect(within(dialog()).getByLabelText("Day (required)")).toHaveValue("2026-12-18");
    expect(within(dialog()).getByRole("combobox", { name: "Length" })).toHaveValue("60");
    expect(within(within(dialog()).getByRole("combobox", { name: "With whom" })).getAllByRole("option").map((o) => o.textContent)).toEqual([
      "No one yet",
      "Dana Example (you)",
      "Morgan Example",
    ]);
    await noAxeViolations();
    setStart("2026-12-19", "14:00");
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: "Length" }), "1 hour 30 minutes");
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Test drive, blue hybrid.");
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "createAppointment").map((r) => r.body)).toEqual([
      {
        rooftopId: workspaceStoreId,
        customerId: workspaceCustomerId,
        type: "Sales",
        scheduledStart: "2026-12-19T19:00:00.000Z",
        scheduledEnd: "2026-12-19T20:30:00.000Z",
        userId: me.userId,
        notes: "Test drive, blue hybrid.",
      },
    ]);
    expect(await screen.findAllByText("Appointment booked.")).not.toHaveLength(0);
    await waitFor(() => {
      // The workspace reads in Eastern Time (the page says so): an Eastern row names no zone, even for a Pacific viewer (I3).
      expect(row()).toHaveTextContent("19 Dec 2026, 2:00 PM to 3:30 PM");
      expect(row()).not.toHaveTextContent("(Eastern Time)");
    });
    expect(row()).toHaveTextContent("Reminder planned for 18 Dec 2026, 2:00 PM");
    expect(within(appointments()).getByRole("button", { name: "Book appointment" })).toHaveFocus();
  });

  it("A_service_booking_says_nothing_about_the_opportunity", async () => {
    const user = userEvent.setup();
    await openWork();
    await openBook(user);
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: "Type" }), "Service");
    expect(dialog()).not.toHaveTextContent("Appointment set");
    expect(dialog()).toHaveTextContent("gets a reminder");
  });

  it("Overlap_explained_with_the_person_s_name", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1, { customerId: "00000000-0000-4000-80c5-000000000063" })] } });
    await openBook(user);
    setStart("2026-12-19", "14:30");
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("This overlaps another appointment for Dana Example.");
    expect(alert).toHaveTextContent("Pick another time or person.");
    expect(within(dialog()).queryByRole("checkbox", { name: "Book it anyway" })).not.toBeInTheDocument();
    await noAxeViolations();
    expect(requestsOf(app, "createAppointment")).toHaveLength(1);
  });

  it("Book_it_anyway_only_with_lead_assign", async () => {
    const user = userEvent.setup();
    const app = await openWork({ stores: [exampleManager], work: { appointments: [customerAppointment(1, { customerId: "00000000-0000-4000-80c5-000000000063" })] } });
    await openBook(user);
    setStart("2026-12-19", "14:30");
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    await within(dialog()).findByRole("alert");
    await user.click(within(dialog()).getByRole("checkbox", { name: "Book it anyway" }));
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "createAppointment")[1]?.body).toMatchObject({ allowOverlap: true });
    expect(requestsOf(app, "createAppointment")[0]?.body).not.toHaveProperty("allowOverlap");
  });

  it("A_refused_person_asks_for_someone_else", async () => {
    const user = userEvent.setup();
    await openWork({ work: { people: { [storeKey]: [me, colleague] }, notForAppointments: [colleague.userId] } });
    await openBook(user);
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: "With whom" }), "Morgan Example");
    setStart("2026-12-19", "14:00");
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    expect(await within(dialog()).findByText("Morgan Example can no longer take appointments at this store. Pick someone else.")).toBeInTheDocument();
  });

  it("A_past_start_and_a_partly_typed_time_are_refused", async () => {
    const user = userEvent.setup();
    const app = await openWork();
    await openBook(user);
    setStart("2026-12-18", "09:00");
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    expect(await within(dialog()).findByText("Pick a time that has not passed.")).toBeInTheDocument();
    setStart("2026-12-18", "");
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    expect(await within(dialog()).findByText("Enter a whole time.")).toBeInTheDocument();
    fireEvent.change(within(dialog()).getByRole("textbox", { name: "Notes" }), { target: { value: "N".repeat(501) } });
    setStart("2026-12-19", "10:00");
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    expect(await within(dialog()).findByText("Shorten the notes: at most 500 characters.")).toBeInTheDocument();
    await noAxeViolations();
    expect(requestsOf(app, "createAppointment")).toHaveLength(0);
  });

  it("No_answer_on_booking_says_we_could_not_tell", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { dropOn: ["createAppointment"] } });
    const reads = requestsOf(app, "listAppointments").length;
    await openBook(user);
    setStart("2026-12-19", "14:00");
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether it was saved.");
    expect(alert).toHaveTextContent("Check the appointments before you book again.");
    await waitFor(() => {
      expect(requestsOf(app, "listAppointments").length).toBeGreaterThan(reads);
    });
  });

  it("Reschedule_sends_the_original_instant_when_day_and_time_are_unchanged", async () => {
    const user = userEvent.setup();
    // The second 1:30 AM of 1 Nov 2026 in Eastern Time (06:30 UTC, after the clocks went back): it does not round-trip.
    const app = await openWork({
      work: { appointments: [customerAppointment(1, { scheduledStart: "2026-11-01T06:30:00.000Z", scheduledEnd: "2026-11-01T07:30:00.000Z", reminderDueAt: null })] },
    });
    await user.click(within(appointments()).getByRole("button", { name: "Show past appointments" }));
    const past = await within(appointments()).findByRole("list", { name: "Past appointments" });
    await user.click(within(past).getByRole("button", { name: "Reschedule" }));
    expect(dialog()).toHaveAccessibleName("Reschedule the appointment");
    expect(within(dialog()).getByLabelText("Start time (required)")).toHaveValue("01:30");
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: "Length" }), "1 hour 30 minutes");
    expect(dialog()).not.toHaveTextContent("new reminder");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "updateAppointment")[0]?.body).toEqual({ scheduledEnd: "2026-11-01T08:00:00.000Z" });
  });

  it("Reschedule_sends_only_changed_keys_with_If_Match_and_says_a_new_reminder_goes_out", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1, { notes: "Old note" })] } });
    const version = customerAppointment(1).rowVersion;
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    expect(within(dialog()).getByLabelText("Day (required)")).toHaveValue("2026-12-19");
    expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Old note");
    expect(within(dialog()).queryByRole("combobox", { name: "Type" })).not.toBeInTheDocument();
    setStart("2026-12-19", "15:00");
    expect(dialog()).toHaveTextContent("The customer gets a new reminder for the new time, unless it is too close to the start.");
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    const sent = requestsOf(app, "updateAppointment")[0];
    expect(sent?.body).toEqual({ scheduledStart: "2026-12-19T20:00:00.000Z", scheduledEnd: "2026-12-19T21:00:00.000Z" });
    expect(sent?.ifMatch).toBe(`"${version}"`);
    expect(await screen.findAllByText("Appointment saved.")).not.toHaveLength(0);
    expect(within(row()).getByRole("button", { name: "Reschedule" })).toHaveFocus();
  });

  it("Reschedule_offers_no_No_one_yet_when_a_person_is_set_and_clears_notes", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1, { notes: "Old note" })], people: { [storeKey]: [me, colleague] } } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    const picker = within(dialog()).getByRole("combobox", { name: "With whom" });
    await waitFor(() => {
      expect(within(picker).getAllByRole("option").map((o) => o.textContent)).toEqual(["Dana Example (you)", "Morgan Example"]);
    });
    await user.clear(within(dialog()).getByRole("textbox", { name: "Notes" }));
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(requestsOf(app, "updateAppointment")).toHaveLength(1);
    });
    expect(requestsOf(app, "updateAppointment")[0]?.body).toEqual({ notes: "" });
  });

  /** Someone else changes the stored appointment after the dialog opened: its data AND its version (C1). */
  function changedBySomeoneElse(app: App, change: Partial<ReturnType<typeof customerAppointment>>) {
    const stored = app.crm.state.work.appointments[0];
    if (stored === undefined) throw new Error("No stored appointment.");
    Object.assign(stored, change, { rowVersion: "AAAAAAAAZZE=" });
  }

  async function saveStaleThenReload(user: ReturnType<typeof userEvent.setup>) {
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(dialog()).queryByRole("alert")).not.toBeInTheDocument();
    });
  }

  it("A_stale_reschedule_keeps_the_fields_and_reloads", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)], people: { [storeKey]: [me, colleague] } } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    setStart("2026-12-19", "16:00");
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Kept note");
    changedBySomeoneElse(app, { userId: colleague.userId, userDisplayName: colleague.displayName });
    await saveStaleThenReload(user);
    expect(requestsOf(app, "getAppointment")).toHaveLength(1);
    expect(within(dialog()).getByLabelText("Start time (required)")).toHaveValue("16:00");
    expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Kept note");
    expect(within(dialog()).getByRole("combobox", { name: "With whom" })).toHaveValue(colleague.userId);
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "updateAppointment")).toHaveLength(2);
    expect(requestsOf(app, "updateAppointment")[1]?.body).toEqual({
      scheduledStart: "2026-12-19T21:00:00.000Z",
      scheduledEnd: "2026-12-19T22:00:00.000Z",
      notes: "Kept note",
    });
    expect(requestsOf(app, "updateAppointment")[1]?.ifMatch).toBe('"AAAAAAAAZZE="');
    expect(app.crm.state.work.appointments[0]?.userId).toBe(colleague.userId);
  });

  it("After_Reload_a_start_someone_else_moved_is_kept_when_only_the_notes_were_typed", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)] } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Bring the title.");
    // 2:00 PM moved to 4:00 PM Eastern by a colleague.
    changedBySomeoneElse(app, { scheduledStart: "2026-12-19T21:00:00Z", scheduledEnd: "2026-12-19T22:00:00Z" });
    await saveStaleThenReload(user);
    expect(within(dialog()).getByLabelText("Start time (required)")).toHaveValue("16:00");
    // Nothing the person chose moves the start: no new-reminder line.
    expect(dialog()).not.toHaveTextContent("The customer gets a new reminder");
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "updateAppointment")[1]?.body).toEqual({ notes: "Bring the title." });
    expect(Date.parse(app.crm.state.work.appointments[0]?.scheduledStart ?? "")).toBe(Date.parse("2026-12-19T21:00:00Z"));
  });

  it("A_second_Reload_follows_a_second_move_someone_else_made", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)] } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Bring the title.");
    changedBySomeoneElse(app, { scheduledStart: "2026-12-19T21:00:00Z", scheduledEnd: "2026-12-19T22:00:00Z" });
    await saveStaleThenReload(user);
    expect(within(dialog()).getByLabelText("Start time (required)")).toHaveValue("16:00");
    // The colleague moves it again, to 5:00 PM: the second Reload follows them too (the baseline moved with the first one).
    const stored = app.crm.state.work.appointments[0];
    if (stored !== undefined) Object.assign(stored, { scheduledStart: "2026-12-19T22:00:00Z", scheduledEnd: "2026-12-19T23:00:00Z", rowVersion: "AAAAAAAAZZF=" });
    await saveStaleThenReload(user);
    expect(within(dialog()).getByLabelText("Start time (required)")).toHaveValue("17:00");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "updateAppointment")[2]?.body).toEqual({ notes: "Bring the title." });
  });

  it("After_Reload_a_person_someone_else_chose_is_kept_when_only_the_notes_were_typed", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)], people: { [storeKey]: [me, colleague] } } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Bring the title.");
    changedBySomeoneElse(app, { userId: colleague.userId, userDisplayName: colleague.displayName });
    await saveStaleThenReload(user);
    expect(within(dialog()).getByRole("combobox", { name: "With whom" })).toHaveValue(colleague.userId);
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "updateAppointment")[1]?.body).toEqual({ notes: "Bring the title." });
    expect(app.crm.state.work.appointments[0]?.userId).toBe(colleague.userId);
  });

  it("After_Reload_notes_someone_else_wrote_are_kept_when_only_the_start_was_moved", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)] } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    setStart("2026-12-19", "15:00");
    changedBySomeoneElse(app, { notes: "Colleague's made-up note." });
    await saveStaleThenReload(user);
    expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Colleague's made-up note.");
    expect(within(dialog()).getByLabelText("Start time (required)")).toHaveValue("15:00");
    expect(dialog()).toHaveTextContent("The customer gets a new reminder for the new time, unless it is too close to the start.");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "updateAppointment")[1]?.body).toEqual({ scheduledStart: "2026-12-19T20:00:00.000Z", scheduledEnd: "2026-12-19T21:00:00.000Z" });
    expect(app.crm.state.work.appointments[0]?.notes).toBe("Colleague's made-up note.");
  });

  // Task 14 review m3: what is typed while the Reload read runs is kept (the merge reads the form as it is when the read answers).
  it("Notes_typed_while_Reload_reads_are_kept_and_sent", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)] } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    setStart("2026-12-19", "15:00");
    changedBySomeoneElse(app, { scheduledEnd: "2026-12-19T19:30:00Z" });
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    const held = app.crm.hold("GET", `/api/appointments/${customerAppointment(1).id}`);
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await held.arrived;
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Bring the title.");
    held.release();
    await waitFor(() => {
      expect(within(dialog()).queryByRole("alert")).not.toBeInTheDocument();
    });
    expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Bring the title.");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "updateAppointment")[1]?.body).toEqual({
      scheduledStart: "2026-12-19T20:00:00.000Z",
      // The colleague made it 30 minutes long; the length was not touched here, so theirs is kept.
      scheduledEnd: "2026-12-19T20:30:00.000Z",
      notes: "Bring the title.",
    });
    expect(app.crm.state.work.appointments[0]?.notes).toBe("Bring the title.");
  });

  // Task 13 review I1: the start is one field. 2:00 PM on Saturday 19 Dec is the opened start.
  it.each([
    { what: "I change only the day, the colleague only the time", mine: ["2026-12-21", "14:00"], theirs: ["2026-12-19T21:00:00Z", "2026-12-19T22:00:00Z"], shown: ["2026-12-19", "16:00"], when: "Saturday, 19 Dec 2026, 4:00 PM" },
    { what: "I change only the time, the colleague only the day", mine: ["2026-12-19", "15:00"], theirs: ["2026-12-21T19:00:00Z", "2026-12-21T20:00:00Z"], shown: ["2026-12-21", "14:00"], when: "Monday, 21 Dec 2026, 2:00 PM" },
    { what: "both change both", mine: ["2026-12-21", "15:00"], theirs: ["2026-12-22T21:00:00Z", "2026-12-22T22:00:00Z"], shown: ["2026-12-22", "16:00"], when: "Tuesday, 22 Dec 2026, 4:00 PM" },
  ])("After Reload a start both changed takes the colleague's start and sends no start: $what", async ({ mine, theirs, shown, when }) => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)] } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    setStart(mine[0] ?? "", mine[1] ?? "");
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Bring the title.");
    changedBySomeoneElse(app, { scheduledStart: theirs[0] ?? "", scheduledEnd: theirs[1] ?? "" });
    await saveStaleThenReload(user);
    expect(within(dialog()).getByLabelText("Day (required)")).toHaveValue(shown[0]);
    expect(within(dialog()).getByLabelText("Start time (required)")).toHaveValue(shown[1]);
    expect(dialog()).toHaveTextContent(`Someone else moved it to ${when}. Choose the day and time again if you still want to move it.`);
    expect(dialog()).not.toHaveTextContent("Save keeps the time you chose");
    expect(dialog()).not.toHaveTextContent("The customer gets a new reminder");
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "updateAppointment")[1]?.body).toEqual({ notes: "Bring the title." });
    expect(Date.parse(app.crm.state.work.appointments[0]?.scheduledStart ?? "")).toBe(Date.parse(theirs[0] ?? ""));
  });

  it("After_the_reset_a_start_chosen_again_is_sent", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)] } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    setStart("2026-12-21", "14:00");
    changedBySomeoneElse(app, { scheduledStart: "2026-12-19T21:00:00Z", scheduledEnd: "2026-12-19T22:00:00Z" });
    await saveStaleThenReload(user);
    setStart("2026-12-21", "14:00");
    expect(dialog()).toHaveTextContent("The customer gets a new reminder for the new time, unless it is too close to the start.");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "updateAppointment")[1]?.body).toEqual({ scheduledStart: "2026-12-21T19:00:00.000Z", scheduledEnd: "2026-12-21T20:00:00.000Z" });
  });

  it("After_Reload_notes_both_changed_keep_mine_and_say_someone_else_changed_them_without_their_text", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)] } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Mine.");
    changedBySomeoneElse(app, { notes: "Colleague's made-up note." });
    await saveStaleThenReload(user);
    const notes = within(dialog()).getByRole("textbox", { name: "Notes" });
    expect(notes).toHaveValue("Mine.");
    expect(notes).toHaveAccessibleDescription("Someone else changed the notes. Save keeps yours.");
    expect(dialog()).not.toHaveTextContent("Colleague's made-up note.");
    await noAxeViolations();
  });

  it("After_Reload_a_person_both_changed_keeps_mine_and_names_theirs", async () => {
    const user = userEvent.setup();
    const third = { userId: "0000000b-0000-4000-8000-0000000000c9", displayName: "Riley Example" };
    const app = await openWork({ work: { appointments: [customerAppointment(1)], people: { [storeKey]: [me, colleague, third] } } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    const picker = within(dialog()).getByRole("combobox", { name: "With whom" });
    await waitFor(() => {
      expect(within(picker).getAllByRole("option")).toHaveLength(3);
    });
    await user.selectOptions(picker, colleague.userId);
    changedBySomeoneElse(app, { userId: third.userId, userDisplayName: third.displayName });
    await saveStaleThenReload(user);
    const after = within(dialog()).getByRole("combobox", { name: "With whom" });
    expect(after).toHaveValue(colleague.userId);
    expect(after).toHaveAccessibleDescription("Someone else changed this to Riley Example. Save keeps yours.");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "updateAppointment")[1]?.body).toEqual({ userId: colleague.userId });
  });

  it("A_reschedule_of_an_appointment_that_can_no_longer_change_says_so", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)] } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    const stored = app.crm.state.work.appointments[0];
    if (stored !== undefined) stored.status = "Cancelled";
    setStart("2026-12-19", "16:00");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    expect(await within(dialog()).findByText("This appointment can no longer be changed.")).toBeInTheDocument();
    expect(within(dialog()).queryByRole("button", { name: "Save" })).not.toBeInTheDocument();
  });

  it.each([
    { action: "Confirm", ask: undefined, confirm: "", status: "Confirmed", toast: "Appointment confirmed." },
    { action: "Showed", ask: "Mark as showed?", confirm: "Mark as showed", status: "Showed", toast: "Marked as showed." },
    { action: "No-show", ask: "Mark as a no-show?", confirm: "Mark as no-show", status: "NoShow", toast: "Marked as a no-show." },
    { action: "Cancel appointment", ask: "Cancel this appointment?", confirm: "Cancel appointment", status: "Cancelled", toast: "Appointment cancelled." },
  ])("$action sends $status with If-Match and focus stays on the row", async ({ action, ask, confirm, status, toast }) => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [started(1)] } });
    await user.click(within(row()).getByRole("button", { name: action }));
    if (ask !== undefined) {
      expect(dialog()).toHaveAccessibleName(ask);
      await noAxeViolations();
      await user.click(within(dialog()).getByRole("button", { name: confirm }));
      await waitFor(() => {
        expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      });
    }
    await waitFor(() => {
      expect(requestsOf(app, "changeAppointmentStatus")).toHaveLength(1);
    });
    expect(requestsOf(app, "changeAppointmentStatus")[0]?.body).toEqual({ status });
    expect(requestsOf(app, "changeAppointmentStatus")[0]?.ifMatch).toBe(`"${customerAppointment(1).rowVersion}"`);
    expect(await screen.findAllByText(toast)).not.toHaveLength(0);
    await waitFor(() => {
      expect(within(row()).getByRole("heading", { level: 3 })).toHaveFocus();
    });
  });

  it("Status_actions_follow_the_server_s_transitions", async () => {
    await openWork({
      work: {
        appointments: [
          started(1, { status: "Confirmed" }),
          customerAppointment(2, { status: "Cancelled", scheduledStart: "2026-12-20T19:00:00Z", scheduledEnd: "2026-12-20T20:00:00Z" }),
          customerAppointment(3, { status: "Showed", scheduledStart: "2026-12-21T19:00:00Z", scheduledEnd: "2026-12-21T20:00:00Z" }),
          customerAppointment(4, { status: "NoShow", scheduledStart: "2026-12-22T19:00:00Z", scheduledEnd: "2026-12-22T20:00:00Z" }),
        ],
      },
    });
    const names = (n: number) => within(row(n)).queryAllByRole("button").map((b) => b.textContent);
    expect(names(0)).toEqual(["Reschedule", "Showed", "No-show", "Cancel appointment"]);
    expect(names(1)).toEqual([]);
    expect(names(2)).toEqual([]);
    expect(names(3)).toEqual([]);
  });

  it("Status_actions_render_nothing_without_appointment_write_at_the_appointment_s_store", async () => {
    const writer = crmStore({ ...exampleStore });
    await openWork({
      stores: [writer, bayReadOnly],
      work: {
        appointments: [
          customerAppointment(1, { rooftopId: bayReadOnly.rooftopId }),
          started(2),
        ],
      },
    });
    expect(within(row(1)).queryAllByRole("button")).toHaveLength(0);
    expect(within(row(0)).getAllByRole("button").map((b) => b.textContent)).toEqual(["Confirm", "Reschedule", "Showed", "No-show", "Cancel appointment"]);
    // Bay Motors (read only) is the store acted for: no booking there.
    expect(within(appointments()).queryByRole("button", { name: "Book appointment" })).not.toBeInTheDocument();
  });

  it("Cancel_says_the_customer_is_not_told", async () => {
    const user = userEvent.setup();
    await openWork({ work: { appointments: [customerAppointment(1)] } });
    await user.click(within(row()).getByRole("button", { name: "Cancel appointment" }));
    expect(dialog()).toHaveTextContent("Cancelling does not tell the customer, and stops their reminder. Let them know yourself.");
    const keep = within(dialog()).getByRole("button", { name: "Keep it" });
    await user.click(keep);
    expect(within(row()).getByRole("button", { name: "Cancel appointment" })).toHaveFocus();
  });

  it("A_stale_status_change_says_so_by_the_row_and_Reload_reads_again", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)], staleOn: ["changeAppointmentStatus"] } });
    const reads = requestsOf(app, "listAppointments").length;
    const confirm = within(row()).getByRole("button", { name: "Confirm" });
    await user.click(confirm);
    const alert = await within(row()).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    expect(alert).toHaveTextContent("Reload to see it as it is now, then try again.");
    expect(confirm).toHaveFocus();
    await noAxeViolations();
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(requestsOf(app, "listAppointments").length).toBeGreaterThan(reads);
    });
    await waitFor(() => {
      expect(within(row()).queryByRole("alert")).not.toBeInTheDocument();
    });
    await user.click(within(row()).getByRole("button", { name: "Confirm" }));
    await waitFor(() => {
      expect(requestsOf(app, "changeAppointmentStatus")).toHaveLength(2);
    });
    expect(app.crm.state.work.appointments[0]?.status).toBe("Confirmed");
  });

  // Final review B Minor 2: the Reload button goes with its banner; focus goes to the row's heading, not the document body.
  it("After_the_row_s_inline_Reload_focus_is_on_the_row_heading", async () => {
    const user = userEvent.setup();
    await openWork({ work: { appointments: [customerAppointment(1)], staleOn: ["changeAppointmentStatus"] } });
    await user.click(within(row()).getByRole("button", { name: "Confirm" }));
    const alert = await within(row()).findByRole("alert");
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(row()).queryByRole("alert")).not.toBeInTheDocument();
    });
    await waitFor(() => {
      expect(within(row()).getByRole("heading", { level: 3 })).toHaveFocus();
    });
    expect(document.body).not.toHaveFocus();
  });

  // Final re-review m2: a colleague moved it into the past, so after Reload its row is gone: focus goes to the list's heading.
  it("After_the_inline_Reload_of_a_row_that_left_the_list_focus_is_on_the_appointments_heading", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)], staleOn: ["changeAppointmentStatus"] } });
    await user.click(within(row()).getByRole("button", { name: "Confirm" }));
    const alert = await within(row()).findByRole("alert");
    const stored = app.crm.state.work.appointments[0];
    if (stored === undefined) throw new Error("No stored appointment.");
    Object.assign(stored, { scheduledStart: "2026-12-17T19:00:00Z", scheduledEnd: "2026-12-17T20:00:00Z", rowVersion: "AAAAAAAAZZ3=" });
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(appointments()).queryByRole("list", { name: "Today and later" })?.querySelectorAll("li") ?? []).toHaveLength(0);
    });
    await waitFor(() => {
      expect(within(appointments()).getByRole("heading", { level: 2 })).toHaveFocus();
    });
    expect(document.body).not.toHaveFocus();
  });

  it.each([
    { at: "2026-12-19T04:59:59Z", said: "11:59:59 PM the day before", showed: false, noShow: false },
    { at: "2026-12-19T05:00:00Z", said: "midnight on the store's day", showed: true, noShow: false },
    { at: "2026-12-19T18:59:59Z", said: "a second before the start", showed: true, noShow: false },
    { at: "2026-12-19T19:00:00Z", said: "the start", showed: true, noShow: true },
  ])("Showed_and_No_show_at_$said", async ({ at, showed, noShow }) => {
    // 2:00 PM Eastern on 19 Dec 2026, on the store's clock (the viewer is in Pacific Time, so the viewer's day would be wrong).
    await openWork({ now: () => new Date(at), viewerZone: "America/Los_Angeles", work: { appointments: [customerAppointment(1)] } });
    const names = within(row()).getAllByRole("button").map((b) => b.textContent);
    expect(names.includes("Showed")).toBe(showed);
    expect(names.includes("No-show")).toBe(noShow);
    expect(names).toContain("Cancel appointment");
  });

  it("A_server_refusal_of_the_start_focuses_the_start_time", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)] } });
    app.crm.state.work.refuse.updateAppointment = { status: 400, slug: "validation-failed", extensions: { errors: { scheduledStart: "Must be in the future." } } };
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    setStart("2026-12-19", "15:00");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(within(dialog()).getByLabelText("Start time (required)")).toHaveFocus();
    });
    expect(dialog()).toHaveTextContent("Enter a whole time.");
  });

  it("An_overlap_for_a_person_with_no_name_never_calls_them_a_customer", async () => {
    const user = userEvent.setup();
    // With someone the store's people list does not name, and whose name the server could not give.
    const app = await openWork({ work: { appointments: [customerAppointment(1, { userId: colleague.userId, userDisplayName: null })] } });
    app.crm.state.work.refuse.updateAppointment = { status: 409, slug: "overlap" };
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    setStart("2026-12-19", "15:00");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).not.toHaveTextContent("Customer with no name");
    expect(alert).toHaveTextContent("This overlaps another appointment for the person it is with.");
  });

  it("A_sales_booking_reads_My_day_the_customer_the_opportunity_and_the_lead_again", async () => {
    const user = userEvent.setup();
    const app = await openWork();
    const customerReads = () => app.crm.customerRequests.filter((r) => r.method === "GET" && r.path.endsWith(workspaceCustomerId)).length;
    const before = customerReads();
    const keys = [crmKeys.myDay(crmStore({ rooftopId: "00000000-0000-4000-8000-0000000000d9", name: "Elsewhere Motors" }).rooftopId), crmKeys.opportunity("00000000-0000-4000-8000-0000000000f1"), crmKeys.lead("00000000-0000-4000-8000-0000000000f2"), crmKeys.leads(workspaceStoreId, {})];
    for (const key of keys) app.queryClient.setQueryData(key, { seeded: true });
    await openBook(user);
    setStart("2026-12-19", "14:00");
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    for (const key of keys) expect(app.queryClient.getQueryState(key)?.isInvalidated).toBe(true);
    await waitFor(() => {
      expect(customerReads()).toBeGreaterThan(before);
    });
  });

  it("A_service_booking_leaves_the_opportunity_and_lead_alone", async () => {
    const user = userEvent.setup();
    const app = await openWork();
    const opportunity = crmKeys.opportunity("00000000-0000-4000-8000-0000000000f1");
    app.queryClient.setQueryData(opportunity, { seeded: true });
    await openBook(user);
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: "Type" }), "Service");
    setStart("2026-12-19", "14:00");
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(app.queryClient.getQueryState(opportunity)?.isInvalidated).toBe(false);
  });

  it("Showed_reads_My_day_the_customer_the_opportunity_and_the_lead_again", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [started(1)] } });
    const keys = [crmKeys.myDay("00000000-0000-4000-8000-0000000000d9"), crmKeys.opportunity("00000000-0000-4000-8000-0000000000f1"), crmKeys.lead("00000000-0000-4000-8000-0000000000f2")];
    for (const key of keys) app.queryClient.setQueryData(key, { seeded: true });
    const customerReads = app.crm.customerRequests.filter((r) => r.method === "GET" && r.path.endsWith(workspaceCustomerId)).length;
    await user.click(within(row()).getByRole("button", { name: "Showed" }));
    await user.click(within(dialog()).getByRole("button", { name: "Mark as showed" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    for (const key of keys) expect(app.queryClient.getQueryState(key)?.isInvalidated).toBe(true);
    await waitFor(() => {
      expect(app.crm.customerRequests.filter((r) => r.method === "GET" && r.path.endsWith(workspaceCustomerId)).length).toBeGreaterThan(customerReads);
    });
  });

  it("Confirm_reads_My_day_and_the_customer_again_but_not_the_opportunity", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [started(1)] } });
    const myDay = crmKeys.myDay("00000000-0000-4000-8000-0000000000d9");
    const opportunity = crmKeys.opportunity("00000000-0000-4000-8000-0000000000f1");
    app.queryClient.setQueryData(myDay, { seeded: true });
    app.queryClient.setQueryData(opportunity, { seeded: true });
    const customerReads = app.crm.customerRequests.filter((r) => r.method === "GET" && r.path.endsWith(workspaceCustomerId)).length;
    await user.click(within(row()).getByRole("button", { name: "Confirm" }));
    await waitFor(() => {
      expect(requestsOf(app, "changeAppointmentStatus")).toHaveLength(1);
    });
    await waitFor(() => {
      expect(app.queryClient.getQueryState(myDay)?.isInvalidated).toBe(true);
    });
    expect(app.queryClient.getQueryState(opportunity)?.isInvalidated).toBe(false);
    await waitFor(() => {
      expect(app.crm.customerRequests.filter((r) => r.method === "GET" && r.path.endsWith(workspaceCustomerId)).length).toBeGreaterThan(customerReads);
    });
  });

  it("Two_clicks_in_one_moment_book_once", async () => {
    const user = userEvent.setup();
    const app = await openWork();
    await openBook(user);
    setStart("2026-12-19", "14:00");
    const save = within(dialog()).getByRole("button", { name: "Book appointment" });
    act(() => {
      fireEvent.click(save);
      fireEvent.click(save);
    });
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "createAppointment")).toHaveLength(1);
  });

  it.each([
    { what: "no answer", setUp: (app: App) => app.crm.state.work.dropOn.push("changeAppointmentStatus") },
    { what: "the API's own 500", setUp: (app: App) => (app.crm.state.work.refuse.changeAppointmentStatus = { status: 500, slug: "server-error" }) },
  ])("A status change with no clear outcome ($what) says we could not tell and reads again", async ({ setUp }) => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [started(1)] } });
    setUp(app);
    const reads = requestsOf(app, "listAppointments").length;
    await user.click(within(row()).getByRole("button", { name: "Confirm" }));
    const alert = await within(row()).findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether it was saved.");
    expect(alert).toHaveTextContent("Check the appointment before you try again.");
    await waitFor(() => {
      expect(requestsOf(app, "listAppointments").length).toBeGreaterThan(reads);
    });
    await noAxeViolations();
  });

});
