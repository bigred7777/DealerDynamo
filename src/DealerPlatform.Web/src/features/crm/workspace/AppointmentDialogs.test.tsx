import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { crmStore, exampleStore } from "../../../test/fixtures/crm";
import { bayReadOnly, colleague, customerAppointment, exampleManager, me, openWork, workspaceCustomerId, workspaceStoreId } from "../../../test/crmWorkspace";
import { appSettled } from "../../../test/settled";

const appointments = () => screen.getByRole("region", { name: "Appointments" });
const dialog = () => screen.getByRole("dialog");
const rows = (list = "Today and later") => within(within(appointments()).getByRole("list", { name: list })).getAllByRole("listitem");
const row = (n = 0) => rows()[n] as HTMLElement;
type App = Awaited<ReturnType<typeof openWork>>;
const requestsOf = (app: App, operation: string) => app.crm.workRequests.filter((r) => r.operation === operation);
const storeKey = workspaceStoreId.toLowerCase();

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
    expect(dialog()).toHaveTextContent("Before the appointment the customer gets a reminder by text or email, if they agreed to get them.");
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
      expect(row()).toHaveTextContent("19 Dec 2026, 2:00 PM to 3:30 PM (Eastern Time)");
    });
    expect(row()).toHaveTextContent("Reminder planned for 18 Dec 2026, 2:00 PM (Eastern Time)");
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

  it("A_stale_reschedule_keeps_the_fields_and_reloads", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { appointments: [customerAppointment(1)], staleOn: ["updateAppointment"] } });
    await user.click(within(row()).getByRole("button", { name: "Reschedule" }));
    setStart("2026-12-19", "16:00");
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Kept note");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(dialog()).queryByRole("alert")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "getAppointment")).toHaveLength(1);
    expect(within(dialog()).getByLabelText("Start time (required)")).toHaveValue("16:00");
    expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Kept note");
    await user.click(within(dialog()).getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "updateAppointment")).toHaveLength(2);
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
    const app = await openWork({ work: { appointments: [customerAppointment(1)] } });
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
          customerAppointment(1, { status: "Confirmed" }),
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
          customerAppointment(2, { scheduledStart: "2026-12-20T19:00:00Z", scheduledEnd: "2026-12-20T20:00:00Z" }),
        ],
      },
    });
    expect(within(row(0)).queryAllByRole("button")).toHaveLength(0);
    expect(within(row(1)).getAllByRole("button").map((b) => b.textContent)).toEqual(["Confirm", "Reschedule", "Showed", "No-show", "Cancel appointment"]);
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
});
