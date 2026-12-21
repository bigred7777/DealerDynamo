import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaOptions } from "../../../test/crmArea";
import { bay, customerIdOf, harbor, harborManager, harborReadOnly, me, morgan, pageAppointment, riley, taskWorld, type TaskWorld, storageText } from "../../../test/crmTasks";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { crmStore, crmStoreIds } from "../../../test/fixtures/crm";
import { customer360 } from "../../../test/fixtures/crmCustomers";
import type { WorkState } from "../../../test/fixtures/crmWork";
import { ReadMeAgain } from "../../../test/ReadMeAgain";
import { appSettled } from "../../../test/settled";
import styles from "./Appointments.module.css";

/**
 * The Appointments page (design 5.2 screen 9, `/crm/appointments`): the selected store's appointments for one store day, in start
 * order, mine or everyone's, with the status actions and Book where the person holds `appointment.write` at the store. Times are on
 * the store's clock. The clock reads 10:00 AM Eastern on 18 Dec 2026. Every value is made up.
 */
type App = ReturnType<typeof renderCrmArea>;

async function openAppointments(world: TaskWorld, options: CrmAreaOptions = {}, work: Partial<WorkState> = {}, route = "/crm/appointments") {
  const crm = taskWorld(world);
  const app = renderCrmArea(route, { stores: [harbor], ...options, crm: { ...crm, ...options.crm, work: { ...crm.work, ...work } } });
  expect(await screen.findByRole("heading", { level: 1, name: "Appointments" })).toBeInTheDocument();
  return app;
}

const requestsOf = (app: App, operation: string) => app.crm.workRequests.filter((r) => r.operation === operation);
const lastList = (app: App) => requestsOf(app, "listAppointments").at(-1)?.query;
const statusLine = () => screen.getByTestId("appointments-status");
const dialog = () => screen.getByRole("dialog");
const dayField = () => screen.getByLabelText("Day");
const rowsOf = () => within(screen.getByRole("list", { name: /^Appointments on / })).getAllByRole("listitem");
const row = (n: number) => rowsOf()[n] as HTMLElement;
const whose = () => screen.getByRole("radiogroup", { name: "Whose appointments" });

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

async function rowsShown(count: number) {
  await waitFor(() => {
    expect(screen.queryAllByRole("heading", { level: 3 })).toHaveLength(count);
  });
}

const day = (from: string, to: string) => ({ from, to });
const eighteenth = day("2026-12-18T05:00:00.000Z", "2026-12-19T05:00:00.000Z");

describe("AppointmentsPage", () => {
  it("Loading_shows_a_status", async () => {
    const app = renderCrmArea("/crm/appointments", { stores: [harbor], crm: taskWorld({ appointments: [pageAppointment(1)] }) });
    const held = app.crm.hold("GET", "/api/appointments");
    await screen.findByRole("heading", { level: 1, name: "Appointments" });
    await held.arrived;
    expect(screen.getByRole("status", { name: "Loading the appointments" })).toBeInTheDocument();
    // The list read is held, so the app is not settled: axe the loading state as it is.
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    await rowsShown(1);
  });

  it("Failed_says_so_and_Try_again_reads_again", async () => {
    const user = userEvent.setup();
    await openAppointments({ appointments: [pageAppointment(1)] }, {}, { refuse: { listAppointments: { status: 403, slug: "forbidden", times: 1 } } });
    expect(await screen.findByRole("heading", { name: "The appointments could not be loaded" })).toBeInTheDocument();
    await noAxeViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    await rowsShown(1);
  });

  it("Empty_says_No_appointments_on_18_Dec_2026_and_for_mine_You_have_none", async () => {
    const user = userEvent.setup();
    await openAppointments({ appointments: [] }, { stores: [harborManager] });
    expect(await screen.findByText("No appointments on 18 Dec 2026.")).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 2, name: "Friday, 18 Dec 2026" })).toBeInTheDocument();
    await noAxeViolations();
    await user.click(within(whose()).getByRole("radio", { name: "Mine" }));
    expect(await screen.findByText("You have no appointments on 18 Dec 2026.")).toBeInTheDocument();
  });

  it("Rows_show_time_customer_type_with_whom_and_status_on_the_store_s_clock_for_a_Pacific_viewer", async () => {
    const app = await openAppointments(
      {
        appointments: [
          pageAppointment(1, { type: "Service", reminderDueAt: "2026-12-17T14:00:00Z", reminderSentAt: "2026-12-17T14:00:00Z" }),
          pageAppointment(2, { userId: morgan.userId, userDisplayName: morgan.displayName, status: "Confirmed", notes: "Bring the second key." }),
          pageAppointment(3, { userId: null, userDisplayName: null }),
          pageAppointment(4, { userId: "00000000-0000-4000-80b0-000000000009", userDisplayName: null }),
        ],
      },
      { stores: [harborManager], viewerZone: "America/Los_Angeles" },
    );
    await rowsShown(4);
    expect(screen.getByText("Times are in Eastern Time, the store's time zone.")).toBeInTheDocument();
    expect(lastList(app)).toEqual({ rooftopId: crmStoreIds.harbor, ...eighteenth, page: "1", pageSize: "100" });
    expect(within(row(0)).getByRole("heading", { level: 3 })).toHaveTextContent("9:00 AM to 10:00 AM");
    expect(within(row(0)).getByRole("link", { name: "Jordan Sample" })).toHaveAttribute("href", `/crm/customers/${customerIdOf(1)}`);
    expect(row(0)).toHaveTextContent("Service");
    expect(row(0)).toHaveTextContent("With Dana Example");
    expect(row(0)).toHaveTextContent("Scheduled");
    expect(row(0)).toHaveTextContent("Reminder sent");
    expect(row(1)).toHaveTextContent("10:00 AM to 11:00 AM");
    expect(row(1)).toHaveTextContent("With Morgan Example");
    expect(row(1)).toHaveTextContent("Confirmed");
    expect(row(1)).toHaveTextContent("Bring the second key.");
    expect(row(2)).toHaveTextContent("With no one yet");
    expect(row(3)).toHaveTextContent("With Name unavailable");
    expect(statusLine()).toHaveTextContent("4 appointments");
    expect(screen.getByText("In order of start time.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("Previous_next_and_Today_move_the_store_day", async () => {
    const user = userEvent.setup();
    const app = await openAppointments({ appointments: [pageAppointment(1)] });
    await rowsShown(1);
    await user.click(screen.getByRole("button", { name: "Next day" }));
    expect(await screen.findByRole("heading", { level: 2, name: "Saturday, 19 Dec 2026" })).toBeInTheDocument();
    await waitFor(() => {
      expect(lastList(app)).toMatchObject(day("2026-12-19T05:00:00.000Z", "2026-12-20T05:00:00.000Z"));
    });
    expect(await screen.findByText("You have no appointments on 19 Dec 2026.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Next day" })).toHaveFocus();
    await user.click(screen.getByRole("button", { name: "Previous day" }));
    await user.click(screen.getByRole("button", { name: "Previous day" }));
    await waitFor(() => {
      expect(lastList(app)).toMatchObject(day("2026-12-17T05:00:00.000Z", "2026-12-18T05:00:00.000Z"));
    });
    expect(dayField()).toHaveValue("2026-12-17");
    await user.click(screen.getByRole("button", { name: "Today" }));
    await rowsShown(1);
    expect(lastList(app)).toMatchObject(eighteenth);
    expect(dayField()).toHaveValue("2026-12-18");
  });

  it("A_day_typed_in_the_field_is_read", async () => {
    const app = await openAppointments({ appointments: [] });
    await screen.findByText("You have no appointments on 18 Dec 2026.");
    fireEvent.change(dayField(), { target: { value: "2026-12-24" } });
    await waitFor(() => {
      expect(lastList(app)).toMatchObject(day("2026-12-24T05:00:00.000Z", "2026-12-25T05:00:00.000Z"));
    });
    expect(screen.getByRole("heading", { level: 2, name: "Thursday, 24 Dec 2026" })).toBeInTheDocument();
    // A half-typed date is not read.
    const reads = requestsOf(app, "listAppointments").length;
    fireEvent.change(dayField(), { target: { value: "" } });
    await appSettled();
    expect(requestsOf(app, "listAppointments")).toHaveLength(reads);
  });

  it("Mine_sends_the_person_and_Everyone_does_not", async () => {
    const user = userEvent.setup();
    const app = await openAppointments({ appointments: [pageAppointment(1), pageAppointment(2, { userId: morgan.userId, userDisplayName: morgan.displayName })] }, { stores: [harborManager] });
    await rowsShown(2);
    expect(lastList(app)).not.toHaveProperty("userId");
    await user.click(within(whose()).getByRole("radio", { name: "Mine" }));
    await rowsShown(1);
    expect(lastList(app)).toMatchObject({ userId: me.userId });
    expect(statusLine()).toHaveTextContent("1 appointment");
  });

  it("Everyone_is_the_default_for_a_manager_and_Mine_for_a_salesperson", async () => {
    const app = await openAppointments({ appointments: [pageAppointment(1)] });
    await rowsShown(1);
    expect(within(whose()).getByRole("radio", { name: "Mine" })).toBeChecked();
    expect(lastList(app)).toMatchObject({ userId: me.userId });
  });

  it("A_salesperson_may_list_everyone_s_appointments_as_the_server_allows", async () => {
    const user = userEvent.setup();
    const app = await openAppointments({ appointments: [pageAppointment(1), pageAppointment(2, { userId: morgan.userId, userDisplayName: morgan.displayName })] });
    await rowsShown(1);
    await user.click(within(whose()).getByRole("radio", { name: "Everyone" }));
    await rowsShown(2);
    expect(lastList(app)).not.toHaveProperty("userId");
  });

  it("A_store_change_reads_that_store_s_today_on_its_own_clock", async () => {
    const user = userEvent.setup();
    const bayPacific = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", timeZone: "America/Los_Angeles" });
    // 1:30 AM on 19 Dec in Eastern Time; still 10:30 PM on 18 Dec in Pacific Time.
    const app = await openAppointments({ appointments: [] }, { stores: [harbor, bayPacific], now: () => new Date("2026-12-19T06:30:00Z") });
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    await waitFor(() => {
      expect(lastList(app)).toMatchObject({ rooftopId: crmStoreIds.harbor, ...day("2026-12-19T05:00:00.000Z", "2026-12-20T05:00:00.000Z") });
    });
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Bay Motors");
    await waitFor(() => {
      expect(lastList(app)).toMatchObject({ rooftopId: crmStoreIds.bay, ...day("2026-12-18T08:00:00.000Z", "2026-12-19T08:00:00.000Z") });
    });
    expect(screen.getByRole("heading", { level: 2, name: "Friday, 18 Dec 2026" })).toBeInTheDocument();
  });

  it("My_day_s_link_shows_mine_today_then_the_address_is_plain", async () => {
    const app = await openAppointments({ appointments: [pageAppointment(1)] }, { stores: [harborManager] }, {}, "/crm/appointments?with=me");
    await rowsShown(1);
    expect(requestsOf(app, "listAppointments")[0]?.query).toEqual({ rooftopId: crmStoreIds.harbor, ...eighteenth, userId: me.userId, page: "1", pageSize: "100" });
    expect(within(whose()).getByRole("radio", { name: "Mine" })).toBeChecked();
    await waitFor(() => {
      expect(app.location()).toBe("/crm/appointments");
    });
  });

  it("The_day_and_choice_are_kept_on_the_way_back_and_never_reach_the_address_storage_or_history", async () => {
    const user = userEvent.setup();
    const app = await openAppointments({ appointments: [] }, { stores: [harborManager] });
    await screen.findByText("No appointments on 18 Dec 2026.");
    await user.click(screen.getByRole("button", { name: "Next day" }));
    await user.click(within(whose()).getByRole("radio", { name: "Mine" }));
    await screen.findByText("You have no appointments on 19 Dec 2026.");
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    await user.click(within(menu()).getByRole("link", { name: "Appointments" }));
    expect(await screen.findByText("You have no appointments on 19 Dec 2026.")).toBeInTheDocument();
    const kept = [...app.locations, JSON.stringify(window.history.state), storageText(sessionStorage), storageText(localStorage)];
    expect(kept.filter((text) => /2026-12-19|with=|userId/.test(text))).toEqual([]);
  });

  it("The_kept_day_is_forgotten_when_someone_else_signs_in", async () => {
    const user = userEvent.setup();
    const app = await openAppointments({ appointments: [] }, { extra: <ReadMeAgain /> });
    await screen.findByText("You have no appointments on 18 Dec 2026.");
    await user.click(screen.getByRole("button", { name: "Next day" }));
    await screen.findByText("You have no appointments on 19 Dec 2026.");
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    app.account.state.userId = "00000000-0000-4000-8000-0000000000b2";
    await user.click(screen.getByRole("button", { name: "Test: read who I am again" }));
    await waitFor(() => {
      expect(app.account.requests.filter((r) => r.path === "/api/me").length).toBeGreaterThanOrEqual(2);
    });
    await appSettled();
    await user.click(within(menu()).getByRole("link", { name: "Appointments" }));
    expect(await screen.findByText(/appointments on 18 Dec 2026\.$/)).toBeInTheDocument();
  });

  it("Confirm_runs_at_once_with_If_Match_and_focuses_the_row_heading", async () => {
    const user = userEvent.setup();
    const app = await openAppointments({ appointments: [pageAppointment(2)] });
    await rowsShown(1);
    await user.click(within(row(0)).getByRole("button", { name: "Confirm" }));
    await waitFor(() => {
      expect(row(0)).toHaveTextContent("Confirmed");
    });
    expect(requestsOf(app, "changeAppointmentStatus").map((r) => [r.body, r.ifMatch])).toEqual([[{ status: "Confirmed" }, `"${pageAppointment(2).rowVersion}"`]]);
    expect(within(row(0)).getByRole("heading", { level: 3 })).toHaveFocus();
  });

  // Final review B Minor 2: after the row's inline Reload, focus is on the row's heading (the Reload button went with its banner).
  it("After_a_stale_Confirm_and_Reload_focus_is_on_the_row_heading", async () => {
    const user = userEvent.setup();
    const app = await openAppointments({ appointments: [pageAppointment(2)] });
    await rowsShown(1);
    app.crm.state.work.staleOn.push("changeAppointmentStatus");
    await user.click(within(row(0)).getByRole("button", { name: "Confirm" }));
    const alert = await within(row(0)).findByRole("alert");
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(row(0)).queryByRole("alert")).not.toBeInTheDocument();
    });
    await waitFor(() => {
      expect(within(row(0)).getByRole("heading", { level: 3 })).toHaveFocus();
    });
  });

  // Final re-review m2: a colleague moved it to another day, so after Reload its row is gone: focus goes to the page's h1.
  it("After_the_inline_Reload_of_a_row_moved_to_another_day_focus_is_on_the_page_heading", async () => {
    const user = userEvent.setup();
    const app = await openAppointments({ appointments: [pageAppointment(2)] });
    await rowsShown(1);
    app.crm.state.work.staleOn.push("changeAppointmentStatus");
    await user.click(within(row(0)).getByRole("button", { name: "Confirm" }));
    const alert = await within(row(0)).findByRole("alert");
    const stored = app.crm.state.work.appointments[0];
    if (stored === undefined) throw new Error("No stored appointment.");
    Object.assign(stored, { scheduledStart: "2026-12-21T15:00:00Z", scheduledEnd: "2026-12-21T16:00:00Z", rowVersion: "AAAAAAAAZZ3=" });
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1 })).toHaveFocus();
    });
    expect(screen.queryByRole("list", { name: /^Appointments on / })).not.toBeInTheDocument();
  });

  it("Showed_is_offered_from_the_start_of_the_store_s_day_and_No_show_only_from_the_start", async () => {
    // Appointment 3 starts at 11:00 AM; the clock reads 10:00 AM.
    await openAppointments({ appointments: [pageAppointment(3)] });
    await rowsShown(1);
    expect(within(row(0)).getByRole("button", { name: "Showed" })).toBeInTheDocument();
    expect(within(row(0)).queryByRole("button", { name: "No-show" })).not.toBeInTheDocument();
  });

  it("A_lead_read_only_person_sees_the_appointments_with_no_Book_appointment_and_no_status_action", async () => {
    await openAppointments({ appointments: [pageAppointment(1)] }, { stores: [harborReadOnly] });
    await rowsShown(1);
    expect(screen.getByText("You can see the appointments but not change them.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Book appointment" })).not.toBeInTheDocument();
    expect(within(row(0)).queryAllByRole("button")).toEqual([]);
    await noAxeViolations();
  });

  it("Actions_follow_appointment_write_at_the_selected_store", async () => {
    const user = userEvent.setup();
    await openAppointments(
      { appointments: [pageAppointment(1), pageAppointment(2, { rooftopId: crmStoreIds.bay })] },
      { stores: [harbor, crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", permissions: ["customer.read", "lead.read"] })] },
    );
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Bay Motors");
    await rowsShown(1);
    expect(within(row(0)).queryAllByRole("button")).toEqual([]);
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    await rowsShown(1);
    expect(within(row(0)).getByRole("button", { name: "Confirm" })).toBeInTheDocument();
  });

  it("Book_after_a_customer_search_books_at_the_selected_store_and_returns_focus", async () => {
    const user = userEvent.setup();
    const app = await openAppointments({ appointments: [], customers: [customer360(1)] }, { stores: [bay, harbor] });
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    await screen.findByText("You have no appointments on 18 Dec 2026.");
    await user.click(screen.getByRole("button", { name: "Book appointment" }));
    expect(dialog()).toHaveAccessibleName("Book an appointment: choose the customer");
    await user.type(within(dialog()).getByRole("searchbox", { name: "Find the customer" }), "Sample");
    await user.click(within(dialog()).getByRole("button", { name: "Search" }));
    await user.click(await within(dialog()).findByRole("button", { name: /Jordan Sample/ }));
    await waitFor(() => {
      expect(dialog()).toHaveAccessibleName("Book an appointment");
    });
    expect(dialog()).toHaveTextContent("For Jordan Sample");
    expect(dialog()).toHaveTextContent("At Harbor Motors.");
    await waitFor(() => {
      expect(within(dialog()).getByRole("combobox", { name: "With whom" })).toHaveValue(me.userId);
    });
    fireEvent.change(within(dialog()).getByLabelText("Day (required)"), { target: { value: "2026-12-18" } });
    fireEvent.change(within(dialog()).getByLabelText("Start time (required)"), { target: { value: "14:00" } });
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Book appointment" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "createAppointment")[0]?.body).toMatchObject({ rooftopId: crmStoreIds.harbor, customerId: customerIdOf(1), scheduledStart: "2026-12-18T19:00:00.000Z" });
    await rowsShown(1);
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Book appointment" })).toHaveFocus();
    });
  });

  it("No_Book_appointment_without_customer_read_to_find_the_customer", async () => {
    await openAppointments({ appointments: [pageAppointment(1)] }, { stores: [crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", permissions: ["lead.read", "appointment.write"] })] });
    await rowsShown(1);
    expect(screen.queryByRole("button", { name: "Book appointment" })).not.toBeInTheDocument();
    expect(within(row(0)).queryByRole("link")).not.toBeInTheDocument();
    expect(within(row(0)).getByRole("button", { name: "Confirm" })).toBeInTheDocument();
  });

  it("Cancelled_appointments_are_listed_and_said_to_be", async () => {
    await openAppointments({ appointments: [pageAppointment(1, { status: "Cancelled" }), pageAppointment(2)] });
    await rowsShown(2);
    expect(row(0)).toHaveTextContent("Cancelled");
    expect(screen.getByText("Cancelled appointments are listed too.")).toBeInTheDocument();
  });

  it("A_push_for_an_appointment_reads_the_list_again", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const app = await openAppointments({ appointments: [pageAppointment(1)] });
      await rowsShown(1);
      await waitFor(() => {
        expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
      });
      app.crm.state.work.appointments.push(pageAppointment(2));
      act(() => {
        fakeRealtime().emitCrm("notify", "crm.appointment.scheduled", { appointmentId: pageAppointment(2).id, rooftopId: crmStoreIds.harbor.toLowerCase() });
      });
      await act(async () => {
        await vi.advanceTimersByTimeAsync(5000);
      });
      await rowsShown(2);
    } finally {
      vi.useRealTimers();
    }
  });

  it("A_404_reads_who_I_am_again_and_says_so", async () => {
    const app = await openAppointments({ appointments: [] }, {}, { refuse: { listAppointments: { status: 404, slug: "not-found", times: 1 } } });
    expect(await screen.findByText("You no longer have access to the appointments at Harbor Motors.")).toBeInTheDocument();
    await waitFor(() => {
      expect(app.account.requests.filter((r) => r.path === "/api/me").length).toBeGreaterThanOrEqual(2);
    });
  });

  it("Notes_never_reach_a_key_the_console_storage_or_the_address", async () => {
    const calls = (["log", "info", "warn", "error", "debug"] as const).map((name) => vi.spyOn(console, name));
    const app = await openAppointments({ appointments: [pageAppointment(1, { notes: "Teal wagon 4417" })] });
    await rowsShown(1);
    expect(row(0)).toHaveTextContent("Teal wagon 4417");
    const said = [
      ...app.locations,
      JSON.stringify(window.history.state),
      storageText(sessionStorage),
      storageText(localStorage),
      JSON.stringify(app.queryClient.getQueryCache().getAll().map((q) => q.queryKey)),
      ...screen.queryAllByRole("status").map((s) => s.textContent),
      ...calls.flatMap((spy) => spy.mock.calls.map((args) => JSON.stringify(args))),
    ];
    expect(said.filter((text) => text.includes("4417"))).toEqual([]);
  });

  // Task 15 review I1: a row's dialog is held by the page, so it outlives the row.
  describe("A dialog whose appointment leaves the day's list", () => {
    const stored = (app: App, n: number) => app.crm.state.work.appointments.find((a) => a.id === pageAppointment(n).id);
    const dayHeading = () => screen.getByRole("heading", { level: 2, name: "Friday, 18 Dec 2026" });

    /** Someone else moves appointment `n` to 21 Dec at 10:00 AM Eastern (the stored row and its version change). */
    function colleagueMoves(app: App, n: number) {
      const row = stored(app, n);
      if (row === undefined) throw new Error("no such appointment");
      row.scheduledStart = "2026-12-21T15:00:00.000Z";
      row.scheduledEnd = "2026-12-21T16:00:00.000Z";
      row.rowVersion = "AAAAAAAAMOVE=";
    }

    it("Rescheduled_to_another_day_it_leaves_and_focus_goes_to_the_next_row", async () => {
      const user = userEvent.setup();
      const app = await openAppointments({ appointments: [pageAppointment(2), pageAppointment(4)] });
      await rowsShown(2);
      await user.click(within(row(0)).getByRole("button", { name: "Reschedule" }));
      fireEvent.change(within(dialog()).getByLabelText("Day (required)"), { target: { value: "2026-12-22" } });
      await user.click(within(dialog()).getByRole("button", { name: "Save" }));
      await waitFor(() => {
        expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      });
      await rowsShown(1);
      expect(stored(app, 2)?.scheduledStart).toBe("2026-12-22T15:00:00.000Z");
      expect(within(row(0)).getByRole("heading", { level: 3 })).toHaveTextContent("12:00 PM to 1:00 PM");
      expect(within(row(0)).getByRole("heading", { level: 3 })).toHaveFocus();
    });

    it("Rescheduled_away_as_the_only_row_focus_goes_to_the_day_heading", async () => {
      const user = userEvent.setup();
      const app = await openAppointments({ appointments: [pageAppointment(2)] });
      await rowsShown(1);
      await user.click(within(row(0)).getByRole("button", { name: "Reschedule" }));
      fireEvent.change(within(dialog()).getByLabelText("Day (required)"), { target: { value: "2026-12-22" } });
      await user.click(within(dialog()).getByRole("button", { name: "Save" }));
      await screen.findByText("You have no appointments on 18 Dec 2026.");
      expect(stored(app, 2)?.scheduledStart).toBe("2026-12-22T15:00:00.000Z");
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      expect(dayHeading()).toHaveFocus();
    });

    it("Moved_to_another_day_by_a_colleague_the_dialog_stays_says_where_and_keeps_what_was_typed", async () => {
      const user = userEvent.setup();
      const app = await openAppointments({ appointments: [pageAppointment(2)] });
      await rowsShown(1);
      await user.click(within(row(0)).getByRole("button", { name: "Reschedule" }));
      fireEvent.change(within(dialog()).getByLabelText("Start time (required)"), { target: { value: "11:30" } });
      await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Bring both keys");
      colleagueMoves(app, 2);
      await user.click(within(dialog()).getByRole("button", { name: "Save" }));
      expect(await within(dialog()).findByText("Someone else changed this record after you opened it.")).toBeInTheDocument();
      await user.click(within(dialog()).getByRole("button", { name: "Reload" }));
      expect(await within(dialog()).findByText("This appointment is now on Monday, 21 Dec 2026.")).toBeInTheDocument();
      await screen.findByText("You have no appointments on 18 Dec 2026.");
      expect(dialog()).toHaveAccessibleName("Reschedule the appointment");
      expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Bring both keys");
      expect(dialog()).toHaveTextContent("Someone else moved it to Monday, 21 Dec 2026, 10:00 AM.");
      await noAxeViolations();
      await user.click(within(dialog()).getByRole("button", { name: "Save" }));
      await waitFor(() => {
        expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      });
      const moves = requestsOf(app, "updateAppointment");
      expect(moves.at(-1)?.body).toEqual({ notes: "Bring both keys" });
      expect(moves.at(-1)?.ifMatch).toBe('"AAAAAAAAMOVE="');
      expect(stored(app, 2)).toMatchObject({ scheduledStart: "2026-12-21T15:00:00.000Z", notes: "Bring both keys" });
      expect(dayHeading()).toHaveFocus();
    });

    it("Given_to_someone_else_while_Mine_is_shown_the_dialog_stays_and_says_with_whom", async () => {
      const user = userEvent.setup();
      const app = await openAppointments({ appointments: [pageAppointment(2)] });
      await rowsShown(1);
      expect(within(whose()).getByRole("radio", { name: "Mine" })).toBeChecked();
      await user.click(within(row(0)).getByRole("button", { name: "Reschedule" }));
      await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Call first");
      const row2 = stored(app, 2);
      if (row2 === undefined) throw new Error("no such appointment");
      row2.userId = riley.userId;
      row2.userDisplayName = riley.displayName;
      row2.rowVersion = "AAAAAAAARILY=";
      await user.click(within(dialog()).getByRole("button", { name: "Save" }));
      await user.click(await within(dialog()).findByRole("button", { name: "Reload" }));
      expect(await within(dialog()).findByText("This appointment is now with Riley Example.")).toBeInTheDocument();
      await screen.findByText("You have no appointments on 18 Dec 2026.");
      expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Call first");
      await noAxeViolations();
    });

    it("A_status_dialog_stays_when_its_appointment_moves_and_Reload_takes_the_new_version", async () => {
      const user = userEvent.setup();
      const app = await openAppointments({ appointments: [pageAppointment(2)] });
      await rowsShown(1);
      await user.click(within(row(0)).getByRole("button", { name: "Cancel appointment" }));
      colleagueMoves(app, 2);
      await user.click(within(dialog()).getByRole("button", { name: "Cancel appointment" }));
      await user.click(await within(dialog()).findByRole("button", { name: "Reload" }));
      expect(await within(dialog()).findByText("This appointment is now on Monday, 21 Dec 2026.")).toBeInTheDocument();
      await user.click(within(dialog()).getByRole("button", { name: "Cancel appointment" }));
      await waitFor(() => {
        expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      });
      expect(requestsOf(app, "changeAppointmentStatus").map((r) => r.ifMatch)).toEqual([`"${pageAppointment(2).rowVersion}"`, '"AAAAAAAAMOVE="']);
      expect(stored(app, 2)?.status).toBe("Cancelled");
      expect(dayHeading()).toHaveFocus();
    });

    // Task 16 review I1: the timing rule (No-show only from the start) is checked again on the copy a Reload read.
    it("A_held_No_show_dialog_offers_no_Yes_after_Reload_when_the_appointment_now_starts_later", async () => {
      const user = userEvent.setup();
      // Appointment 1 started at 9:00 AM; the clock reads 10:00 AM.
      const app = await openAppointments({ appointments: [pageAppointment(1)] });
      await rowsShown(1);
      await user.click(within(row(0)).getByRole("button", { name: "No-show" }));
      colleagueMoves(app, 1);
      await user.click(within(dialog()).getByRole("button", { name: "Mark as no-show" }));
      await user.click(await within(dialog()).findByRole("button", { name: "Reload" }));
      expect(
        await within(dialog()).findByText("This appointment now starts on Monday, 21 Dec 2026 at 10:00 AM, so it cannot be marked as a no-show yet."),
      ).toBeInTheDocument();
      expect(within(dialog()).getByText("This appointment is now on Monday, 21 Dec 2026.")).toBeInTheDocument();
      expect(within(dialog()).queryByRole("button", { name: "Mark as no-show" })).not.toBeInTheDocument();
      expect(within(dialog()).queryByRole("button", { name: "Reload" })).not.toBeInTheDocument();
      await noAxeViolations();
      expect(requestsOf(app, "changeAppointmentStatus")).toHaveLength(1);
      expect(stored(app, 1)?.status).toBe("Scheduled");
    });

    it("A_held_Showed_dialog_offers_no_Yes_after_Reload_when_the_appointment_moved_to_a_later_day", async () => {
      const user = userEvent.setup();
      // Appointment 3 starts at 11:00 AM today: Showed is offered from the start of its day.
      const app = await openAppointments({ appointments: [pageAppointment(3)] });
      await rowsShown(1);
      await user.click(within(row(0)).getByRole("button", { name: "Showed" }));
      colleagueMoves(app, 3);
      await user.click(within(dialog()).getByRole("button", { name: "Mark as showed" }));
      await user.click(await within(dialog()).findByRole("button", { name: "Reload" }));
      expect(
        await within(dialog()).findByText("This appointment now starts on Monday, 21 Dec 2026 at 10:00 AM, so it cannot be marked as showed yet."),
      ).toBeInTheDocument();
      expect(within(dialog()).queryByRole("button", { name: "Mark as showed" })).not.toBeInTheDocument();
      expect(requestsOf(app, "changeAppointmentStatus")).toHaveLength(1);
    });

    // Task 16 review m5: a newer copy from the list (a push re-read it) replaces the one the dialog opened with.
    it("A_held_status_dialog_takes_a_newer_copy_the_list_read", async () => {
      vi.useFakeTimers({ shouldAdvanceTime: true });
      try {
        const user = userEvent.setup({ advanceTimers: (ms) => vi.advanceTimersByTime(ms) });
        const app = await openAppointments({ appointments: [pageAppointment(2)] });
        await rowsShown(1);
        await waitFor(() => {
          expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
        });
        await user.click(within(row(0)).getByRole("button", { name: "Cancel appointment" }));
        const reads = requestsOf(app, "listAppointments").length;
        const row2 = stored(app, 2);
        if (row2 === undefined) throw new Error("no such appointment");
        row2.notes = "Customer asked for the morning";
        row2.rowVersion = "AAAAAAAANEWR=";
        act(() => {
          fakeRealtime().emitCrm("notify", "crm.appointment.changed", { appointmentId: pageAppointment(2).id, rooftopId: crmStoreIds.harbor.toLowerCase() });
        });
        await act(async () => {
          await vi.advanceTimersByTimeAsync(5000);
        });
        await waitFor(() => {
          expect(requestsOf(app, "listAppointments").length).toBeGreaterThan(reads);
        });
        await appSettled();
        await user.click(within(dialog()).getByRole("button", { name: "Cancel appointment" }));
        await waitFor(() => {
          expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
        });
        expect(requestsOf(app, "changeAppointmentStatus").map((r) => r.ifMatch)).toEqual(['"AAAAAAAANEWR="']);
      } finally {
        vi.useRealTimers();
      }
    });

    it("Showed_keeps_the_row_and_focuses_its_heading", async () => {
      const user = userEvent.setup();
      const app = await openAppointments({ appointments: [pageAppointment(1)] });
      await rowsShown(1);
      await user.click(within(row(0)).getByRole("button", { name: "Showed" }));
      await user.click(within(dialog()).getByRole("button", { name: "Mark as showed" }));
      await waitFor(() => {
        expect(row(0)).toHaveTextContent("Showed");
      });
      expect(stored(app, 1)?.status).toBe("Showed");
      expect(within(row(0)).getByRole("heading", { level: 3 })).toHaveFocus();
    });
  });

  // Task 16 review m5 (Task 15 I2): a kept page past the end moves back to the last page that has appointments.
  it("A_kept_page_past_the_end_moves_back_to_the_last_page", async () => {
    const user = userEvent.setup();
    const many = Array.from({ length: 101 }, (_, i) =>
      pageAppointment(i + 1, { scheduledStart: "2026-12-18T20:00:00.000Z", scheduledEnd: "2026-12-18T21:00:00.000Z" }),
    );
    const app = await openAppointments({ appointments: many });
    await rowsShown(100);
    await user.click(within(screen.getByRole("navigation", { name: "Appointment pages" })).getByRole("button", { name: "Next" }));
    await rowsShown(1);
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    // One appointment leaves the day meanwhile (the stored list really changes).
    const first = app.crm.state.work.appointments[0];
    if (first === undefined) throw new Error("no appointment");
    first.scheduledStart = "2026-12-21T15:00:00.000Z";
    first.scheduledEnd = "2026-12-21T16:00:00.000Z";
    await user.click(within(menu()).getByRole("link", { name: "Appointments" }));
    await screen.findByRole("heading", { level: 1, name: "Appointments" });
    await rowsShown(100);
    expect(requestsOf(app, "listAppointments").map((r) => r.query["page"]).slice(-2)).toEqual(["2", "1"]);
    expect(screen.queryByRole("navigation", { name: "Appointment pages" })).not.toBeInTheDocument();
  });

  it("Cancelled_rows_are_muted_and_still_say_Cancelled", async () => {
    await openAppointments({ appointments: [pageAppointment(1, { status: "Cancelled" }), pageAppointment(2)] });
    await rowsShown(2);
    const muted = (styles.cancelledRow ?? "").split(" ")[0] ?? "";
    expect(muted).not.toBe("");
    expect(row(0)).toHaveClass(muted);
    expect(row(1)).not.toHaveClass(muted);
    expect(within(row(0)).getByText("Cancelled")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("Book_needs_appointment_write_at_the_selected_store", async () => {
    const user = userEvent.setup();
    const bayNoWrite = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", permissions: ["customer.read", "lead.read", "lead.write"] });
    await openAppointments({ appointments: [] }, { stores: [harbor, bayNoWrite] });
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    expect(await screen.findByRole("button", { name: "Book appointment" })).toBeInTheDocument();
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Bay Motors");
    await screen.findByText("You have no appointments on 18 Dec 2026.");
    await waitFor(() => {
      expect(screen.queryByRole("button", { name: "Book appointment" })).not.toBeInTheDocument();
    });
  });
});
