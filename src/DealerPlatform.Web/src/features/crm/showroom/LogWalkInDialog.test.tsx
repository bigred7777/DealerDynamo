import { onlineManager } from "@tanstack/react-query";
import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { ReadMeAgain } from "../../../test/ReadMeAgain";
import { renderCrmArea, type CrmAreaResult } from "../../../test/crmArea";
import { comeBack, failure, floorShown, gets, here, hereHeading, meReads, movingClock, noAxeViolations, noZoneStore, openFloor, paths, returnToWindow, storeId, visitors, writes } from "../../../test/crmShowroomPage";
import { appointment, crmStore, crmStoreIds, exampleStore, salespersonCodes } from "../../../test/fixtures/crm";
import { customer360 } from "../../../test/fixtures/crmCustomers";
import { maxOpenVisits, queueOf, showroomPeople as p, visitOf, type BoardVisit, type QueueMember, type ShowroomState } from "../../../test/fixtures/crmShowroom";
import { appSettled } from "../../../test/settled";
import { crmKeys } from "../crmKeys";

/**
 * The Log a walk-in dialog (CRM showroom design 5.3), through the page: who came, why, who takes them, today's appointment, a customer
 * who is here already, and every way a save can end. 10:00 AM Eastern on 18 Dec 2026. All people are made up.
 */
const start = "/api/showroom/visits";
const jordan = customer360(1); // Jordan Sample
const casey = customer360(2); // Casey Placeholder
const names: Record<string, string> = { [p.me]: "Dana Example", [p.morgan]: "Morgan Example", [p.riley]: "Riley Example", [p.avery]: "Avery Fictional" };
const everyone = Object.entries(names).map(([userId, displayName]) => ({ userId, displayName }));
/** 2:00 PM with Riley Example. */
const booked = (over: Parameters<typeof appointment>[1] = {}) => appointment(1, { customerId: jordan.id, scheduledStart: "2026-12-18T19:00:00Z", scheduledEnd: "2026-12-18T20:00:00Z", userId: p.riley, userDisplayName: "Riley Example", ...over });
const hintText = "Jordan Sample has an appointment today at 2:00 PM with Riley Example.";
const unclear = "We could not tell whether the walk-in was logged.";
const nobody = "Nobody is available. A walk-in needs a named salesperson.";
const forbidden = "You no longer have access to this.";
const notRead = "We could not read the list again. Check your connection before you try again.";
const visitOfJordan = (over: Partial<BoardVisit> = {}) => visitOf(1, { customerId: jordan.id, customerName: "Jordan Sample", arrivedAt: "2026-12-18T14:50:00Z", ...over });

const user = () => userEvent.setup();
const opener = () => screen.getByRole("button", { name: "Log a walk-in" });
const dialog = () => screen.getByRole("dialog", { name: "Log a walk-in" });
const inside = () => within(dialog());
const press = (name: string) => inside().getByRole("button", { name });
const radio = (name: string | RegExp) => inside().getByRole("radio", { name });
const field = (name: string) => inside().getByRole("textbox", { name: new RegExp(`^${name}`) });
const picker = () => inside().getByRole("combobox", { name: /^Who is with the customer/ });
const posts = (app: CrmAreaResult) => writes(app).filter((r) => r.path === start);
const appointmentReads = (app: CrmAreaResult) => app.crm.workRequests.filter((r) => r.operation === "listAppointments");
const closed = () =>
  waitFor(() => {
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });
const readMe = () => {
  act(() => {
    screen.getByText("Test: read who I am again").click();
  });
};

type Options = Parameters<typeof openFloor>[1] & { visits?: BoardVisit[]; queue?: QueueMember[]; appointments?: ReturnType<typeof appointment>[]; failing?: ShowroomState["failing"] };

async function openDialog({ visits = [], queue = queueOf(p.morgan, p.riley), appointments = [], failing = [], ...options }: Options = {}) {
  const app = openFloor(visits, {
    ...options,
    crm: { customers: [jordan, casey], work: { appointments, people: { [storeId]: everyone } }, ...options.crm },
    showroom: { queues: { [storeId]: queue }, ...options.showroom },
  });
  await floorShown();
  app.crm.state.showroom.failing.push(...failing);
  await user().click(opener());
  await appSettled();
  return app;
}
async function choose(name = "Jordan Sample") {
  const u = user();
  await u.type(inside().getByRole("searchbox"), name.split(" ")[1] ?? name);
  await u.click(press("Search"));
  await u.click(await inside().findByRole("button", { name: new RegExp(`^${name}`) }));
  await appSettled();
}
async function typeNew(values: Record<string, string>) {
  const u = user();
  await u.click(radio("New customer"));
  for (const [name, value] of Object.entries(values)) {
    await u.clear(field(name));
    await u.type(field(name), value);
  }
}
const save = () => user().click(press("Log walk-in"));
const toast = (text: string) => screen.findAllByText(text);

afterEach(() => {
  onlineManager.setOnline(true);
  vi.useRealTimers();
});

describe("Log a walk-in: the customer", () => {
  it("Finds_a_customer_and_logs_them_with_the_next_up", async () => {
    const app = await openDialog();
    expect(radio("Find a customer")).toBeChecked();
    expect(radio("Fresh")).toBeChecked();
    expect(radio("Next up: Morgan Example")).toBeChecked();
    await noAxeViolations();
    await choose();
    // The pressed result has gone: focus stays in the dialog.
    expect(press("Choose another customer")).toHaveFocus();
    await noAxeViolations();
    await save();
    await closed();
    expect(posts(app).map((r) => r.body)).toEqual([{ rooftopId: storeId, customerId: jordan.id, newCustomer: null, upType: "Fresh", salespersonId: null }]);
    expect(await toast("Walk-in logged for Morgan Example.")).not.toHaveLength(0);
    expect(visitors(here())).toEqual(["Jordan Sample"]);
    expect(hereHeading()).toHaveFocus();
    await waitFor(() => {
      expect(screen.getByText("Next up: Riley Example")).toBeInTheDocument();
    });
    await noAxeViolations();
  });

  it("A_new_customer_with_the_help_line_and_a_name_required", async () => {
    const app = await openDialog();
    const u = user();
    await u.click(radio("New customer"));
    expect(dialog()).toHaveTextContent("If this person is already a customer (same email, or same phone and last name), the visit is logged for them.");
    await save();
    expect(inside().getByText("Enter a first or last name.")).toBeInTheDocument();
    expect(field("Last name")).toHaveFocus();
    await noAxeViolations();
    await u.type(field("First name"), "Alex");
    expect(inside().queryByText("Enter a first or last name.")).not.toBeInTheDocument();
    await u.type(field("Phone"), "555");
    await u.type(field("Email"), "alex");
    await save();
    expect(inside().getByText("Enter a phone number with its area code.")).toBeInTheDocument();
    expect(inside().getByText("Enter a whole email address.")).toBeInTheDocument();
    expect(field("Phone")).toHaveFocus();
    expect(writes(app)).toEqual([]);
    await typeNew({ Phone: "(555) 010-0077", Email: "alex@example.com" });
    await u.click(radio("Be-back"));
    await save();
    await closed();
    expect(posts(app).map((r) => r.body)).toEqual([
      { rooftopId: storeId, customerId: null, newCustomer: { firstName: "Alex", lastName: null, phone: "(555) 010-0077", email: "alex@example.com" }, upType: "BeBack", salespersonId: null },
    ]);
    expect(await toast("Walk-in logged for Morgan Example.")).not.toHaveLength(0);
    // Nothing asked for appointments of someone who may not be a customer yet.
    expect(appointmentReads(app)).toEqual([]);
  });

  it("Typed_values_survive_a_look_at_the_search", async () => {
    await openDialog();
    await typeNew({ "First name": "Alex" });
    await user().click(radio("Find a customer"));
    await user().click(radio("New customer"));
    expect(field("First name")).toHaveValue("Alex");
  });

  it("Without_customer_read_only_a_new_customer", async () => {
    await openDialog({ stores: [crmStore({ ...exampleStore, permissions: ["lead.read", "lead.write"] })] });
    expect(inside().queryByRole("radio", { name: "Find a customer" })).not.toBeInTheDocument();
    expect(inside().queryByRole("searchbox")).not.toBeInTheDocument();
    expect(field("First name")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("No_customer_chosen_is_said_and_focused", async () => {
    const app = await openDialog();
    await save();
    expect(inside().getByText("Choose a customer, or choose New customer.")).toBeInTheDocument();
    expect(inside().getByRole("searchbox")).toHaveFocus();
    await noAxeViolations();
    await choose();
    expect(inside().queryByText("Choose a customer, or choose New customer.")).not.toBeInTheDocument();
    await user().click(press("Choose another customer"));
    expect(inside().getByRole("searchbox")).toHaveFocus();
    expect(writes(app)).toEqual([]);
  });
});

describe("Log a walk-in: today's appointment", () => {
  it("Preselects_type_and_person_and_both_can_be_changed", async () => {
    const app = await openDialog({ appointments: [booked()] });
    await choose();
    expect(inside().getByText(hintText)).toBeInTheDocument();
    expect(radio("Appointment")).toBeChecked();
    expect(radio("Someone else")).toBeChecked();
    expect(picker()).toHaveValue(p.riley);
    await noAxeViolations();
    // One request, for the store's day, whatever happened in the search box.
    expect(appointmentReads(app).map((r) => r.query)).toEqual([{ rooftopId: storeId, customerId: jordan.id, from: "2026-12-18T05:00:00.000Z", to: "2026-12-19T05:00:00.000Z", page: "1", pageSize: "100" }]);
    const u = user();
    await u.click(radio("Be-back"));
    await u.selectOptions(picker(), "Avery Fictional");
    expect(radio("Be-back")).toBeChecked();
    await save();
    await closed();
    expect(posts(app)[0]?.body).toMatchObject({ upType: "BeBack", salespersonId: p.avery });
    expect(await toast("Walk-in logged for Avery Fictional.")).not.toHaveLength(0);
  });

  it("As_it_stands_it_is_logged_for_the_appointment_s_person", async () => {
    const app = await openDialog({ appointments: [booked()] });
    await choose();
    await save();
    await closed();
    expect(posts(app)[0]?.body).toMatchObject({ upType: "Appointment", salespersonId: p.riley });
  });

  it.each([
    ["service", booked({ type: "Service" })],
    ["cancelled", booked({ status: "Cancelled" })],
    ["tomorrow", booked({ scheduledStart: "2026-12-19T14:00:00Z" })],
    ["another store", booked({ rooftopId: crmStoreIds.bay })],
    ["another customer", booked({ customerId: casey.id })],
  ])("No_hint_for_%s", async (_what, row) => {
    await openDialog({ appointments: [row], stores: [exampleStore, crmStore({ rooftopId: crmStoreIds.bay, name: "Zulu Motors" })] });
    await choose();
    expect(inside().queryByText(/has an appointment today/)).not.toBeInTheDocument();
    expect(radio("Fresh")).toBeChecked();
    expect(radio("Next up: Morgan Example")).toBeChecked();
  });

  it("A_late_hint_does_not_undo_a_choice_and_saving_waits_for_it", async () => {
    const app = await openDialog({ appointments: [booked()] });
    const held = app.crm.hold("GET", "/api/appointments");
    const u = user();
    await u.type(inside().getByRole("searchbox"), "Sample");
    await u.click(press("Search"));
    await u.click(await inside().findByRole("button", { name: /^Jordan Sample/ }));
    await held.arrived;
    expect(inside().getByText("Checking today's appointments")).toBeInTheDocument();
    expect(await axe(dialog())).toHaveNoViolations();
    expect(press("Log walk-in")).toHaveAttribute("aria-disabled", "true");
    await save();
    await u.click(radio("Be-back"));
    held.release();
    expect(await inside().findByText(hintText)).toBeInTheDocument();
    expect(radio("Be-back")).toBeChecked();
    expect(picker()).toHaveValue(p.riley);
    expect(press("Log walk-in")).not.toHaveAttribute("aria-disabled");
    expect(writes(app)).toEqual([]);
  });

  it("A_failed_check_is_said_and_does_not_block", async () => {
    const app = await openDialog({ crm: { customers: [jordan, casey], work: { appointments: [booked()], people: { [storeId]: everyone }, refuse: { listAppointments: { status: 403, slug: "forbidden", title: "No." } } } } });
    await choose();
    expect(inside().getByText("Today's appointments could not be checked.")).toBeInTheDocument();
    await noAxeViolations();
    await save();
    await closed();
    expect(posts(app)).toHaveLength(1);
  });

  it("Offline_the_held_back_check_does_not_block", async () => {
    await openDialog({ appointments: [booked()] });
    const u = user();
    await u.type(inside().getByRole("searchbox"), "Sample");
    await u.click(press("Search"));
    const result = await inside().findByRole("button", { name: /^Jordan Sample/ });
    onlineManager.setOnline(false);
    await u.click(result);
    expect(inside().getByText("Today's appointments could not be checked.")).toBeInTheDocument();
    expect(press("Log walk-in")).not.toHaveAttribute("aria-disabled");
  });

  it("An_appointment_person_who_cannot_take_customers_is_not_preselected", async () => {
    await openDialog({ appointments: [booked({ userId: p.pat, userDisplayName: "Pat Sample" })] });
    await choose();
    expect(inside().getByText("Jordan Sample has an appointment today at 2:00 PM with Pat Sample.")).toBeInTheDocument();
    expect(radio("Appointment")).toBeChecked();
    expect(radio("Next up: Morgan Example")).toBeChecked();
  });

  it("The_hint_is_in_the_store_s_time_for_a_viewer_elsewhere", async () => {
    const app = await openDialog({ appointments: [booked()], viewerZone: "Asia/Tokyo" });
    await choose();
    expect(inside().getByText(hintText)).toBeInTheDocument();
    expect(appointmentReads(app).map((r) => [r.query["from"], r.query["to"]])).toEqual([["2026-12-18T05:00:00.000Z", "2026-12-19T05:00:00.000Z"]]);
  });

  it("Saving_waits_for_the_people_when_the_appointment_names_one", async () => {
    const app = openFloor([], { crm: { customers: [jordan, casey], work: { appointments: [booked()], people: { [storeId]: everyone } } }, showroom: { queues: { [storeId]: queueOf(p.morgan) } } });
    await floorShown();
    const held = app.crm.hold("GET", "/api/crm/assignable-people");
    const u = user();
    await u.click(opener());
    await held.arrived;
    await u.type(inside().getByRole("searchbox"), "Sample");
    await u.click(press("Search"));
    await u.click(await inside().findByRole("button", { name: /^Jordan Sample/ }));
    expect(inside().getByText("Checking today's appointments")).toBeInTheDocument();
    await u.click(radio("Someone else"));
    expect(inside().getByText("Loading the people who can take customers")).toBeInTheDocument();
    expect(await axe(dialog())).toHaveNoViolations();
    expect(press("Log walk-in")).toHaveAttribute("aria-disabled", "true");
    await save();
    expect(posts(app)).toEqual([]);
    held.release();
    await waitFor(() => {
      expect(press("Log walk-in")).not.toHaveAttribute("aria-disabled");
    });
    expect(picker()).toHaveValue(p.riley);
  });

  it("An_appointment_with_nobody_names_nobody", async () => {
    await openDialog({ appointments: [booked({ userId: null, userDisplayName: null })] });
    await choose();
    expect(inside().getByText("Jordan Sample has an appointment today at 2:00 PM.")).toBeInTheDocument();
    expect(radio("Next up: Morgan Example")).toBeChecked();
    await noAxeViolations();
  });

  it("With_no_time_zone_no_appointment_request_and_it_says_so", async () => {
    const app = await openDialog({ stores: [noZoneStore], appointments: [booked()] });
    await choose();
    expect(inside().getByText("This store has no time zone set, so today's appointments are not checked.")).toBeInTheDocument();
    expect(appointmentReads(app)).toEqual([]);
    expect(radio("Fresh")).toBeChecked();
    await noAxeViolations();
    await save();
    await closed();
    expect(visitors(here())).toEqual(["Jordan Sample"]);
  });
});

describe("Log a walk-in: who takes them", () => {
  it("Someone_picked_and_then_Next_up_sends_nobody", async () => {
    const app = await openDialog();
    await choose();
    const u = user();
    await u.click(radio("Someone else"));
    await u.selectOptions(picker(), "Avery Fictional");
    await u.click(radio("Next up: Morgan Example"));
    await save();
    await closed();
    expect(posts(app)[0]?.body).toMatchObject({ salespersonId: null });
  });

  it("Nobody_available_explains_and_selects_someone_else", async () => {
    const app = await openDialog({ queue: queueOf([p.morgan, "Away"], [p.riley, "WithCustomer"]) });
    expect(inside().getByText(nobody)).toBeInTheDocument();
    const next = radio("Next up");
    expect(next).toHaveAttribute("aria-disabled", "true");
    expect(next).not.toBeDisabled();
    expect(next).toHaveAccessibleDescription(nobody);
    expect(radio("Someone else")).toBeChecked();
    await user().click(next);
    expect(radio("Someone else")).toBeChecked();
    await noAxeViolations();
    await choose();
    await save();
    expect(inside().getByText("Choose who is with the customer.")).toBeInTheDocument();
    expect(picker()).toHaveFocus();
    await noAxeViolations();
    expect(writes(app)).toEqual([]);
    await user().selectOptions(picker(), "Dana Example (you)");
    expect(inside().queryByText("Choose who is with the customer.")).not.toBeInTheDocument();
    await save();
    await closed();
    expect(posts(app)[0]?.body).toMatchObject({ salespersonId: p.me });
  });

  it("The_queue_moving_under_the_dialog_is_followed", async () => {
    const app = await openDialog({ queue: queueOf(p.morgan) });
    app.crm.state.showroom.queues[storeId] = queueOf([p.morgan, "Away"]);
    await returnToWindow();
    expect(radio("Someone else")).toBeChecked();
    expect(inside().getByText(nobody)).toBeInTheDocument();
    app.crm.state.showroom.queues[storeId] = queueOf(p.riley);
    await returnToWindow();
    expect(radio("Next up: Riley Example")).toBeChecked();
  });

  it("Refused_409_offers_someone_else", async () => {
    const app = await openDialog({ queue: queueOf(p.morgan) });
    await choose();
    app.crm.state.showroom.queues[storeId] = [];
    const queueReads = gets(app, paths.queue).length;
    await save();
    await waitFor(() => {
      expect(picker()).toHaveFocus();
    });
    expect(inside().getByText("The walk-in was not logged.")).toBeInTheDocument();
    expect(inside().getAllByText(nobody)).not.toHaveLength(0);
    expect(radio("Someone else")).toBeChecked();
    expect(press("Choose another customer")).toBeInTheDocument();
    expect(gets(app, paths.queue)).toHaveLength(queueReads + 1);
    await noAxeViolations();
    expect(posts(app)).toHaveLength(1);
  });

  it("A_named_person_refused_is_said_at_the_picker", async () => {
    const app = await openDialog();
    await choose();
    await user().click(radio("Someone else"));
    await user().selectOptions(picker(), "Avery Fictional");
    const avery = app.crm.state.showroom.people[p.avery];
    if (avery !== undefined) avery.canTakeCustomers = false;
    app.crm.state.work.people[storeId] = everyone.filter((x) => x.userId !== p.avery);
    await save();
    expect(await inside().findByText("This person can no longer take customers here. Choose someone else.")).toBeInTheDocument();
    await waitFor(() => {
      expect(picker()).toHaveFocus();
    });
    await waitFor(() => {
      expect(within(picker()).queryByRole("option", { name: "Avery Fictional" })).not.toBeInTheDocument();
    });
    expect(picker()).toHaveValue("");
    await noAxeViolations();
  });

  it("People_who_cannot_be_read_can_be_asked_for_again", async () => {
    await openDialog({ queue: [], crm: { customers: [jordan], work: { people: { [storeId]: everyone }, refuse: { listAssignablePeople: { status: 403, slug: "forbidden", title: "No." } } } } });
    expect(inside().getByText("The people who can take customers could not be read.")).toBeInTheDocument();
    await noAxeViolations();
    await user().click(press("Try again"));
    expect(await inside().findByRole("combobox", { name: /^Who is with the customer/ })).toBeInTheDocument();
  });

  it("A_queue_that_cannot_be_read_does_not_stop_a_walk_in", async () => {
    const app = openFloor([], { crm: { customers: [jordan] }, showroom: { queues: { [storeId]: queueOf(p.morgan) }, failing: [failure("GET", "/up-queue", 503, "service-unavailable", { times: 50 })] } });
    await floorShown();
    await user().click(opener());
    expect(radio("Next up")).toBeChecked();
    expect(radio("Next up")).not.toHaveAttribute("aria-disabled");
    await choose();
    await save();
    await closed();
    expect(posts(app)).toHaveLength(1);
  });
});

describe("Log a walk-in: already in the showroom", () => {
  const already = "Jordan Sample is already in the showroom with Riley Example since 9:50 AM.";

  it("Already_here_cannot_be_logged_and_shows_the_visit", async () => {
    const app = await openDialog({ visits: [visitOf(5, { arrivedAt: "2026-12-18T14:00:00Z" }), visitOfJordan()] });
    await choose();
    expect(inside().getByText(already)).toBeInTheDocument();
    expect(inside().queryByRole("button", { name: "Log walk-in" })).not.toBeInTheDocument();
    await noAxeViolations();
    await user().click(press("Show the visit"));
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "End visit: Jordan Sample" })).toHaveFocus();
    });
    expect(writes(app)).toEqual([]);
  });

  it("One_from_an_earlier_day_says_its_date_and_one_with_nobody_names_nobody", async () => {
    const app = await openDialog({ visits: [visitOfJordan({ arrivedAt: "2026-12-17T22:40:00Z", salespersonId: null, salespersonName: null })] });
    await choose();
    expect(inside().getByText("Jordan Sample is already in the showroom since 17 Dec 2026, 5:40 PM.")).toBeInTheDocument();
    await noAxeViolations();
    expect(writes(app)).toEqual([]);
  });

  it("Another_greeter_logged_them_a_moment_ago", async () => {
    const app = await openDialog();
    await choose();
    app.crm.state.showroom.visits[storeId] = [visitOfJordan()];
    await save();
    expect(await inside().findByText(already)).toBeInTheDocument();
    expect(dialog().contains(document.activeElement)).toBe(true);
    expect(posts(app)).toEqual([]);
  });

  it("The_first_save_does_not_wait_on_a_list_that_cannot_be_read", async () => {
    const app = await openDialog();
    await choose();
    app.crm.state.showroom.failing = [failure("GET", "/open-visits", 503, "service-unavailable")];
    await save();
    await closed();
    expect(posts(app)).toHaveLength(1);
  });

  it("With_more_open_visits_it_says_what_was_checked", async () => {
    await openDialog({ visits: Array.from({ length: maxOpenVisits + 1 }, (_, i) => visitOf(i + 10, { arrivedAt: new Date(Date.UTC(2026, 11, 18, 10, i)).toISOString() })) });
    await choose();
    expect(inside().getByText("Only the 200 most recent open visits were checked.")).toBeInTheDocument();
    expect(press("Log walk-in")).toBeInTheDocument();
    await noAxeViolations(dialog());
  }, 30_000);
});

describe("Log a walk-in: someone of that name is here", () => {
  const line = "Someone named Jordan Sample is in the showroom already. Check before you log this walk-in.";

  it("A_typed_name_of_someone_here_is_said_and_does_not_block", async () => {
    const app = await openDialog({ visits: [visitOfJordan()] });
    await typeNew({ "First name": "jordan", "Last name": "Sampl" });
    expect(inside().queryByText(line)).not.toBeInTheDocument();
    await user().type(field("Last name"), "e");
    expect(inside().getByText(line)).toBeInTheDocument();
    await noAxeViolations();
    await save();
    await closed();
    expect(posts(app)).toHaveLength(1);
  });

  it("Nobody_of_that_name_or_a_chosen_customer_says_nothing", async () => {
    await openDialog({ visits: [visitOfJordan()] });
    await typeNew({ "First name": "Jordan" });
    expect(inside().queryByText(/^Someone named/)).not.toBeInTheDocument();
    await user().type(field("Last name"), "Sample");
    expect(inside().getByText(line)).toBeInTheDocument();
    await user().click(radio("Find a customer"));
    expect(inside().queryByText(line)).not.toBeInTheDocument();
  });

  it("One_s_own_visit_read_after_the_save_is_not_someone_of_that_name", async () => {
    const app = await openDialog();
    await typeNew({ "First name": "Jordan", "Last name": "Sample" });
    const sent = app.crm.hold("POST", start);
    await save();
    await sent.arrived;
    sent.release();
    const queue = app.crm.hold("GET", paths.open);
    await queue.arrived;
    app.crm.state.showroom.visits[storeId] = [visitOfJordan()];
    act(() => {
      app.queryClient.setQueryData(crmKeys.openVisits(storeId), { visits: [visitOfJordan()], more: false });
    });
    // On the page behind it the visit is listed already.
    await waitFor(() => {
      expect(document.querySelector("[data-row]")).toHaveTextContent("Jordan Sample");
    });
    expect(dialog()).toBeInTheDocument();
    expect(inside().queryByText(line)).not.toBeInTheDocument();
    queue.release();
    await closed();
  });
});

describe("Log a walk-in: saved", () => {
  it("What_the_CRM_shows_of_the_customer_and_the_floor_is_read_again", async () => {
    const app = await openDialog();
    const keys = [crmKeys.customer(jordan.id), crmKeys.timeline(jordan.id), crmKeys.opportunity("o"), crmKeys.lead("l")];
    for (const key of keys) app.queryClient.setQueryData(key, {});
    app.queryClient.setQueryData(crmKeys.customers("", 1), {});
    const stale = (key: readonly unknown[]) => app.queryClient.getQueryState(key)?.isInvalidated;
    await choose();
    const [boards, queues] = [gets(app, paths.board).length, gets(app, paths.queue).length];
    await save();
    await closed();
    await appSettled();
    expect(keys.map(stale)).toEqual([true, true, true, true]);
    // Nobody new, so the customer lists are as they were.
    expect(stale(crmKeys.customers("", 1))).toBe(false);
    expect(gets(app, paths.board)).toHaveLength(boards + 1);
    expect(gets(app, paths.queue)).toHaveLength(queues + 1);
    await user().click(opener());
    await typeNew({ "First name": "Alex" });
    await save();
    await closed();
    expect(stale(crmKeys.customers("", 1))).toBe(true);
  });

  it("The_toast_names_who_really_got_it", async () => {
    const app = await openDialog();
    await choose();
    app.crm.state.showroom.queues[storeId] = queueOf(p.avery, p.morgan);
    await save();
    await closed();
    expect(await toast("Walk-in logged for Avery Fictional.")).not.toHaveLength(0);
  });

  it("An_existing_customer_used_is_said", async () => {
    await openDialog();
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    await save();
    await closed();
    expect(await toast("Walk-in logged for Morgan Example. An existing customer was used: Jordan Sample.")).not.toHaveLength(0);
    await noAxeViolations();
  });

  it("A_typed_customer_who_was_here_already_is_said_to_have_two_visits", async () => {
    await openDialog({ visits: [visitOfJordan()] });
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    await save();
    await closed();
    expect(await toast("Walk-in logged for Morgan Example. An existing customer was used: Jordan Sample. They already had an open visit: end one of the two.")).not.toHaveLength(0);
    await noAxeViolations();
    expect(visitors(here())).toEqual(["Jordan Sample", "Jordan Sample"]);
  });

  it("Saved_but_the_list_could_not_be_read_names_nobody", async () => {
    const app = await openDialog();
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    app.crm.state.showroom.failing = [failure("GET", "/open-visits", 503, "service-unavailable", { times: 2 })];
    await save();
    await closed();
    expect(await toast("Walk-in logged. An existing customer was used.")).not.toHaveLength(0);
    await noAxeViolations();
    expect(posts(app)).toHaveLength(1);
  });

  it("Cancel_changes_nothing_and_returns_to_the_button", async () => {
    const app = await openDialog();
    await typeNew({ "First name": "Alex" });
    await user().click(press("Cancel"));
    await waitFor(() => {
      expect(opener()).toHaveFocus();
    });
    expect(writes(app)).toEqual([]);
    await user().click(opener());
    await user().click(radio("New customer"));
    expect(field("First name")).toHaveValue("");
  });
});

// Review Focus 3.
describe("Log a walk-in: an unclear outcome", () => {
  const lost = (status = 500) => failure("POST", start, status, "server-error", { afterCommit: true });
  const earlier = "We could not tell whether an earlier walk-in was logged.";
  const tick = () => inside().getByRole("checkbox", { name: "This is not the same person" });
  const sameNameTick = () => inside().getByRole("checkbox", { name: "This is a different person with the same name" });
  const reopen = async () => {
    await user().click(press("Cancel"));
    await closed();
    await user().click(opener());
    await appSettled();
  };
  const here9 = "Jordan Sample is already in the showroom with Morgan Example since 10:00 AM.";

  it.each([
    ["a_500", 500],
    ["no_answer", 0],
  ])("After_%s_the_chosen_customer_is_shown_here_and_a_second_press_sends_nothing", async (_what, status) => {
    const app = await openDialog({ failing: [lost(status)] });
    await choose();
    await user().click(radio("Be-back"));
    await save();
    expect(await inside().findByText(unclear)).toBeInTheDocument();
    expect(inside().getByText(here9)).toBeInTheDocument();
    expect(radio("Be-back")).toBeChecked();
    expect(press("Choose another customer")).toBeInTheDocument();
    expect(inside().queryByRole("button", { name: "Log walk-in" })).not.toBeInTheDocument();
    // Not through the form either.
    const form = dialog().querySelector("form:not([role=search])");
    if (form !== null) fireEvent.submit(form);
    await noAxeViolations();
    expect(posts(app)).toHaveLength(1);
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(1);
  });

  it("A_typed_customer_of_that_name_is_shown_and_needs_its_own_tick", async () => {
    const app = await openDialog({ failing: [lost()] });
    await typeNew({ "First name": "Alex", "Last name": "Fictional" });
    await save();
    expect(await inside().findByText(unclear)).toBeInTheDocument();
    expect(inside().getByText("Alex Fictional is already in the showroom with Morgan Example since 10:00 AM.")).toBeInTheDocument();
    expect(field("First name")).toHaveValue("Alex");
    expect(press("Show the visit")).toBeInTheDocument();
    expect(inside().queryByText(/^Someone named/)).not.toBeInTheDocument();
    expect(inside().queryByRole("checkbox", { name: "This is not the same person" })).not.toBeInTheDocument();
    await noAxeViolations();
    await save();
    await waitFor(() => {
      expect(sameNameTick()).toHaveFocus();
    });
    expect(posts(app)).toHaveLength(1);
    // Correcting the name does not open a way round it: the visit still has to be told apart.
    await user().type(field("First name"), "a");
    expect(tick()).toBeInTheDocument();
    await save();
    await appSettled();
    expect(posts(app)).toHaveLength(1);
    // Two people can have one name: said on purpose, the second one is logged.
    await user().type(field("First name"), "{Backspace}");
    await user().click(sameNameTick());
    await noAxeViolations();
    await save();
    await closed();
    expect(posts(app)).toHaveLength(2);
  });

  it("A_typed_name_of_the_customer_a_try_was_for_needs_the_tick", async () => {
    const app = await openDialog({ failing: [lost()] });
    await choose();
    await save();
    expect(await inside().findByText(here9)).toBeInTheDocument();
    await typeNew({ "First name": "jordan", "Last name": "sample" });
    await save();
    await waitFor(() => {
      expect(sameNameTick()).toHaveFocus();
    });
    expect(posts(app)).toHaveLength(1);
  });

  it.each(["typed", "chosen"])("After_a_%s_try_whose_visit_was_shown_other_walk_ins_are_not_stopped", async (how) => {
    const app = await openDialog({ queue: queueOf(p.morgan, p.riley, p.avery, p.pat, p.me), failing: [lost()] });
    if (how === "typed") await typeNew({ "First name": "Pat", "Last name": "Sample" });
    else await choose();
    await save();
    expect(await inside().findByText(/is already in the showroom/)).toBeInTheDocument();
    await user().click(press("Cancel"));
    await closed();
    for (let n = 0; n < 4; n += 1) {
      // Another greeter logs one in between.
      app.crm.state.showroom.visits[storeId]?.push(visitOf(20 + n, { customerName: `Other ${String(n)}`, arrivedAt: `2026-12-18T15:00:1${String(n)}Z` }));
      await returnToWindow();
      await user().click(opener());
      await typeNew({ "First name": "Casey", "Last name": ["One", "Two", "Three", "Four"][n] ?? "" });
      expect(inside().queryByRole("checkbox")).not.toBeInTheDocument();
      expect(inside().queryByText(earlier)).not.toBeInTheDocument();
      await user().click(radio("Someone else"));
      await user().selectOptions(picker(), p.riley);
      await save();
      await closed();
    }
    expect(posts(app)).toHaveLength(5);
    if (how === "chosen") return;
    // The same name again is still asked about.
    await user().click(opener());
    await typeNew({ "First name": "pat", "Last name": "sample" });
    expect(sameNameTick()).toBeInTheDocument();
  }, 30_000);

  it("The_same_email_under_another_spelling_is_asked_about_after_the_dialog_closed", async () => {
    const app = await openDialog({ failing: [lost()] });
    await typeNew({ "First name": "Pat", "Last name": "Sample", Email: "pat@example.com" });
    await save();
    expect(await inside().findByText(/^Pat Sample is already in the showroom/)).toBeInTheDocument();
    await reopen();
    await typeNew({ "First name": "Patricia", "Last name": "Sample", Email: "Pat@example.com" });
    expect(inside().getByText("Pat Sample, with Morgan Example, since 10:00 AM")).toBeInTheDocument();
    await noAxeViolations();
    await save();
    await waitFor(() => {
      expect(tick()).toHaveFocus();
    });
    expect(posts(app)).toHaveLength(1);
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(1);
  });

  it("A_try_nobody_was_shown_is_not_settled_by_what_is_said_of_somebody_else", async () => {
    const app = await openDialog({ visits: [visitOfJordan()] });
    await typeNew({ "First name": "Pat", "Last name": "Sample" });
    const sent = app.crm.hold("POST", start);
    await save();
    await sent.arrived;
    app.crm.state.showroom.failing = [lost(), failure("GET", "/open-visits", 503, "service-unavailable")];
    sent.release();
    expect(await inside().findByText(notRead)).toBeInTheDocument();
    await user().click(press("Cancel"));
    await closed();
    await returnToWindow();
    await user().click(opener());
    await choose();
    expect(inside().getByText(/^Jordan Sample is already in the showroom/)).toBeInTheDocument();
    await reopen();
    await typeNew({ "First name": "Patricia" });
    expect(tick()).toBeInTheDocument();
    expect(inside().getByText("Pat Sample, with Morgan Example, since 10:00 AM")).toBeInTheDocument();
    expect(posts(app)).toHaveLength(1);
  });

  it("After_a_try_whose_visit_has_another_name_only_the_first_walk_in_is_stopped", async () => {
    const app = await openDialog({ queue: queueOf(p.morgan, p.riley, p.avery, p.pat, p.me), failing: [lost()] });
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    await save();
    await inside().findByText("It may be this visit:");
    await user().click(press("Cancel"));
    await closed();
    for (let n = 0; n < 4; n += 1) {
      app.crm.state.showroom.visits[storeId]?.push(visitOf(20 + n, { customerName: `Other ${String(n)}`, arrivedAt: `2026-12-18T15:00:1${String(n)}Z` }));
      await returnToWindow();
      await user().click(opener());
      await typeNew({ "First name": "Casey", "Last name": ["One", "Two", "Three", "Four"][n] ?? "" });
      if (n === 0) {
        expect(inside().getByText("Jordan Sample, with Morgan Example, since 10:00 AM")).toBeInTheDocument();
        expect(inside().queryByText(/^Other/)).not.toBeInTheDocument();
        await user().click(tick());
      } else expect(inside().queryByRole("checkbox")).not.toBeInTheDocument();
      await user().click(radio("Someone else"));
      await user().selectOptions(picker(), p.riley);
      await save();
      await closed();
    }
    expect(posts(app)).toHaveLength(5);
  }, 30_000);

  it("Show_the_visit_settles_the_try_too", async () => {
    const app = await openDialog({ failing: [lost()] });
    await typeNew({ "First name": "Pat", "Last name": "Sample" });
    await save();
    await inside().findByText(/^Pat Sample is already in the showroom/);
    await user().click(press("Show the visit"));
    await closed();
    await user().click(opener());
    await typeNew({ "First name": "Robin" });
    expect(inside().queryByRole("checkbox")).not.toBeInTheDocument();
    expect(posts(app)).toHaveLength(1);
  });

  it("A_try_doubts_only_the_visit_of_its_own_name", async () => {
    const app = await openDialog({ failing: [lost()] });
    await typeNew({ "First name": "Pat", "Last name": "Sample" });
    await save();
    await inside().findByText(unclear);
    app.crm.state.showroom.visits[storeId]?.push(visitOf(20, { customerName: "Other Example", arrivedAt: "2026-12-18T15:00:10Z" }));
    await returnToWindow();
    await typeNew({ "First name": "Patricia" });
    expect(inside().getByText("Pat Sample, with Morgan Example, since 10:00 AM")).toBeInTheDocument();
    expect(inside().queryByText(/^Other Example, with/)).not.toBeInTheDocument();
  });

  it("A_try_whose_visit_was_never_shown_is_still_asked_about", async () => {
    const outage = failure("GET", "/open-visits", 503, "service-unavailable");
    const app = await openDialog();
    await typeNew({ "First name": "Pat", "Last name": "Sample" });
    const sent = app.crm.hold("POST", start);
    await save();
    await sent.arrived;
    app.crm.state.showroom.failing = [lost(), outage];
    sent.release();
    expect(await inside().findByText(notRead)).toBeInTheDocument();
    await user().click(press("Cancel"));
    await closed();
    await returnToWindow();
    // Looked at and closed again: nothing was asked, so nothing was answered.
    await user().click(opener());
    await user().click(press("Cancel"));
    await closed();
    await user().click(opener());
    await typeNew({ "First name": "Patricia" });
    expect(tick()).toBeInTheDocument();
    expect(inside().getByText("Pat Sample, with Morgan Example, since 10:00 AM")).toBeInTheDocument();
  });

  it("A_visit_told_apart_and_saved_past_is_not_asked_about_again", async () => {
    const app = await openDialog({ failing: [failure("POST", start, 502, "bad-gateway")] });
    await typeNew({ "First name": "Pat", "Last name": "Sample" });
    await save();
    await inside().findByText(unclear);
    await user().click(press("Cancel"));
    await closed();
    app.crm.state.showroom.visits[storeId] = [visitOf(20, { customerName: "Other Example" })];
    await returnToWindow();
    await user().click(opener());
    await typeNew({ "First name": "Alex" });
    await user().click(tick());
    await save();
    await closed();
    await user().click(opener());
    await typeNew({ "First name": "Robin" });
    expect(inside().queryByRole("checkbox")).not.toBeInTheDocument();
    expect(posts(app)).toHaveLength(2);
  });

  it("After_an_abandoned_try_other_walk_ins_are_held_up_once_then_never", async () => {
    const app = await openDialog({ queue: queueOf(p.me, p.morgan, p.riley, p.avery), failing: [failure("POST", start, 502, "bad-gateway")] });
    await typeNew({ "First name": "Pat", "Last name": "Sample" });
    await save();
    await inside().findByText(unclear);
    await user().click(press("Cancel"));
    await closed();
    const asked: boolean[] = [];
    for (const [round, name] of ["Alex", "Robin", "Taylor"].entries()) {
      // Somebody else logs a visit of the same kind, then this greeter logs another customer.
      app.crm.state.showroom.visits[storeId]?.push(visitOf(30 + round, { customerName: `Other ${name}`, arrivedAt: `2026-12-18T15:00:1${String(round)}Z` }));
      await returnToWindow();
      await user().click(opener());
      await typeNew({ "First name": name });
      const question = inside().queryByRole("checkbox");
      asked.push(question !== null);
      if (question !== null) await user().click(question);
      await save();
      await closed();
    }
    expect(asked).toEqual([true, false, false]);
    expect(posts(app)).toHaveLength(4);
  });

  it("The_ticks_and_Show_the_visit_are_beside_the_live_region_and_the_words_in_it", async () => {
    const app = await openDialog({ failing: [lost()] });
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    await save();
    await inside().findByText(unclear);
    const inLiveRegion = (element: HTMLElement) => element.closest("[role=status]") !== null;
    expect(inLiveRegion(inside().getByText("It may be this visit:"))).toBe(true);
    expect(inLiveRegion(inside().getByText("Jordan Sample, with Morgan Example, since 10:00 AM"))).toBe(true);
    expect(inLiveRegion(tick())).toBe(false);
    expect(tick()).toHaveAccessibleDescription(/It may be this visit:.*Jordan Sample, with Morgan Example, since 10:00 AM/);
    // The same name: the visit can be shown.
    app.crm.state.showroom.visits[storeId] = [visitOfJordan()];
    await returnToWindow();
    await typeNew({ "First name": "Jordan", "Last name": "Sample" });
    expect(inLiveRegion(sameNameTick())).toBe(false);
    expect(inLiveRegion(press("Show the visit"))).toBe(false);
    // Here already.
    await user().click(radio("Find a customer"));
    await choose();
    expect(inLiveRegion(inside().getByText(/^Jordan Sample is already in the showroom/))).toBe(true);
    expect(inLiveRegion(press("Show the visit"))).toBe(false);
    await noAxeViolations();
  });

  it("A_save_for_the_chosen_customer_ends_their_try", async () => {
    const app = await openDialog({ failing: [failure("POST", start, 502, "bad-gateway")] });
    await choose();
    await save();
    await inside().findByText(unclear);
    await save();
    await closed();
    // With a try left, an unread list would stop this one.
    await user().click(opener());
    await choose("Casey Placeholder");
    app.crm.state.showroom.failing = [failure("GET", "/open-visits", 503, "service-unavailable")];
    await save();
    await closed();
    expect(posts(app)).toHaveLength(3);
  });

  it("A_visit_under_another_name_needs_the_tick", async () => {
    const app = await openDialog({ failing: [lost()] });
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    await save();
    expect(await inside().findByText(unclear)).toBeInTheDocument();
    expect(inside().getByText("It may be this visit:")).toBeInTheDocument();
    expect(inside().getByText("Jordan Sample, with Morgan Example, since 10:00 AM")).toBeInTheDocument();
    await noAxeViolations();
    await save();
    await waitFor(() => {
      expect(tick()).toHaveFocus();
    });
    expect(posts(app)).toHaveLength(1);
    await user().click(tick());
    await save();
    await closed();
    expect(posts(app)).toHaveLength(2);
  });

  it("A_new_visit_after_the_tick_needs_a_new_one", async () => {
    const app = await openDialog({ failing: [lost()] });
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    await save();
    await waitFor(tick);
    await user().click(tick());
    app.crm.state.showroom.visits[storeId]?.push(visitOf(8, { arrivedAt: "2026-12-18T15:00:30Z" }));
    await save();
    await waitFor(() => {
      expect(tick()).not.toBeChecked();
    });
    expect(inside().getByText("It may be one of these visits:")).toBeInTheDocument();
    expect(posts(app)).toHaveLength(1);
  });

  it("Unclear_and_nothing_new_reads_first_then_sends_once", async () => {
    const app = await openDialog({ failing: [failure("POST", start, 502, "bad-gateway")] });
    await choose();
    await save();
    expect(await inside().findByText(unclear)).toBeInTheDocument();
    expect(inside().getByText("The list was read again and does not show this walk-in.")).toBeInTheDocument();
    await noAxeViolations();
    expect(posts(app)).toHaveLength(1);
    // The floor too: read once with the page, and again now (the queue also when the dialog opened).
    expect(gets(app, paths.board)).toHaveLength(2);
    expect(gets(app, paths.queue)).toHaveLength(3);
    const reads = gets(app, paths.open).length;
    await save();
    await closed();
    expect(posts(app)).toHaveLength(2);
    expect(gets(app, paths.open)).toHaveLength(reads + 2);
    expect(visitors(here())).toEqual(["Jordan Sample"]);
  });

  it("A_commit_that_shows_only_after_the_re_read_is_found_by_the_next_press", async () => {
    const app = await openDialog({ failing: [failure("POST", start, 504, "gateway-timeout")] });
    await choose();
    await save();
    await inside().findByText(unclear);
    app.crm.state.showroom.visits[storeId] = [visitOfJordan({ arrivedAt: "2026-12-18T15:00:00Z" })];
    await save();
    expect(await inside().findByText("Jordan Sample is already in the showroom with Riley Example since 10:00 AM.")).toBeInTheDocument();
    expect(posts(app)).toHaveLength(1);
  });

  it("Offline_it_does_not_claim_the_list_was_read_again_and_sends_nothing", async () => {
    const app = await openDialog({ failing: [lost(0)] });
    await choose();
    const reads = gets(app, paths.open).length;
    onlineManager.setOnline(false);
    await save();
    expect(await inside().findByText(unclear)).toBeInTheDocument();
    expect(inside().getByText(notRead)).toBeInTheDocument();
    expect(inside().queryByText(/was read again/)).not.toBeInTheDocument();
    await noAxeViolations();
    await save();
    await appSettled();
    expect(inside().getByText(notRead)).toBeInTheDocument();
    expect(posts(app)).toHaveLength(1);
    expect(gets(app, paths.open)).toHaveLength(reads);
    act(() => {
      onlineManager.setOnline(true);
    });
    expect(await inside().findByText(here9)).toBeInTheDocument();
    expect(inside().queryByText(notRead)).not.toBeInTheDocument();
  });

  it("A_failed_re_read_then_a_failed_read_before_the_second_press_sends_nothing", async () => {
    const app = await openDialog();
    await choose();
    const outage = failure("GET", "/open-visits", 503, "service-unavailable", { times: 3 });
    app.crm.state.showroom.failing = [lost(), outage];
    await save();
    expect(await inside().findByText(notRead)).toBeInTheDocument();
    await save();
    await appSettled();
    expect(posts(app)).toHaveLength(1);
    expect(inside().getByText(notRead)).toBeInTheDocument();
    await save();
    expect(await inside().findByText(here9)).toBeInTheDocument();
    expect(posts(app)).toHaveLength(1);
  });

  it("Typed_after_a_chosen_try_the_visit_still_has_to_be_told_apart", async () => {
    const app = await openDialog({ failing: [lost()] });
    await choose();
    await save();
    expect(await inside().findByText(here9)).toBeInTheDocument();
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    expect(inside().queryByText(/does not show this walk-in/)).not.toBeInTheDocument();
    expect(inside().getByText("It may be this visit:")).toBeInTheDocument();
    await save();
    await waitFor(() => {
      expect(tick()).toHaveFocus();
    });
    expect(posts(app)).toHaveLength(1);
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(1);
  });

  it("Chosen_after_a_typed_try_it_is_still_unclear_and_needs_the_tick", async () => {
    const app = await openDialog({ failing: [lost()] });
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    await save();
    await inside().findByText(unclear);
    await user().click(radio("Find a customer"));
    await choose("Casey Placeholder");
    expect(inside().getByText(unclear)).toBeInTheDocument();
    await save();
    await waitFor(() => {
      expect(tick()).toHaveFocus();
    });
    expect(posts(app)).toHaveLength(1);
  });

  it("Cancel_and_opening_again_does_not_forget_the_try", async () => {
    const app = await openDialog({ failing: [lost()] });
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    await save();
    await inside().findByText(unclear);
    await reopen();
    // Nothing is said until there is somebody it could be about.
    expect(inside().queryByText("It may be this visit:")).not.toBeInTheDocument();
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    expect(inside().getByText(earlier)).toBeInTheDocument();
    expect(inside().getByText("Jordan Sample, with Morgan Example, since 10:00 AM")).toBeInTheDocument();
    await noAxeViolations();
    await save();
    await waitFor(() => {
      expect(tick()).toHaveFocus();
    });
    expect(posts(app)).toHaveLength(1);
    await user().click(tick());
    await save();
    await closed();
    expect(posts(app)).toHaveLength(2);
  });

  it("Opened_again_after_a_try_a_list_that_cannot_be_read_stops_the_save_and_says_so", async () => {
    const app = await openDialog({ failing: [failure("POST", start, 502, "bad-gateway")] });
    await typeNew({ "First name": "Alex" });
    await save();
    await inside().findByText(unclear);
    await reopen();
    await choose("Casey Placeholder");
    app.crm.state.showroom.failing = [failure("GET", "/open-visits", 503, "service-unavailable")];
    await save();
    // This one was not sent, so nobody has to wonder about it.
    expect(await inside().findByText("The walk-in was not logged.")).toBeInTheDocument();
    expect(inside().getByText(notRead)).toBeInTheDocument();
    expect(posts(app)).toHaveLength(1);
    await save();
    await closed();
    expect(posts(app)).toHaveLength(2);
  });

  it("A_save_that_goes_through_for_them_ends_the_wondering_and_is_not_taken_for_another_try", async () => {
    const bad = () => failure("POST", start, 502, "bad-gateway");
    const app = await openDialog({ failing: [bad()] });
    await typeNew({ "First name": "Alex", "Last name": "Fictional" });
    await save();
    await inside().findByText(unclear);
    await reopen();
    // Someone else goes through: their visit is known, so it is not Alex's.
    await choose();
    await save();
    await closed();
    await user().click(opener());
    await typeNew({ "First name": "Robin" });
    expect(inside().queryByText(earlier)).not.toBeInTheDocument();
    // Alex goes through too: a visit logged by somebody else after that is no longer taken for the first try.
    await typeNew({ "First name": "Alex", "Last name": "Fictional" });
    await save();
    await closed();
    app.crm.state.showroom.visits[storeId]?.push(visitOf(8, { arrivedAt: "2026-12-18T15:00:30Z" }));
    await returnToWindow();
    await user().click(opener());
    await typeNew({ "First name": "Robin" });
    expect(inside().queryByText(earlier)).not.toBeInTheDocument();
    expect(posts(app)).toHaveLength(3);
  });

  it.each(["another_store", "another_page"])("After_going_to_%s_and_back_the_try_is_kept_with_the_page", async (where) => {
    const [bay, harbor] = [crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" }), crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" })];
    const app = renderCrmArea("/crm/showroom", { stores: [bay, harbor], crm: { customers: [jordan], showroom: { queues: { [bay.rooftopId]: queueOf(p.morgan) }, failing: [lost()] } } });
    await floorShown();
    const u = user();
    await u.click(opener());
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    await save();
    await inside().findByText(unclear);
    await u.click(press("Cancel"));
    if (where === "another_store") {
      app.crm.state.showroom.visits[harbor.rooftopId] = [visitOf(20)];
      await u.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
      await floorShown();
      // It says nothing about this store's visits.
      await u.click(opener());
      await typeNew({ "First name": "J" });
      expect(inside().queryByText(earlier)).not.toBeInTheDocument();
      await u.click(press("Cancel"));
      await u.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Bay Motors");
    } else {
      const menu = within(screen.getByRole("navigation", { name: "Main menu" }));
      await u.click(menu.getByRole("link", { name: "Tasks" }));
      await screen.findByRole("heading", { level: 1, name: "Tasks" });
      await u.click(menu.getByRole("link", { name: "Showroom" }));
    }
    await floorShown();
    await u.click(opener());
    await typeNew({ "First name": "J" });
    expect(app.crm.state.showroom.visits[bay.rooftopId]).toHaveLength(1);
    // The page keeps each store's own tries; they go with the page.
    if (where === "another_store") expect(inside().getByText(earlier)).toBeInTheDocument();
    else expect(inside().queryByText(earlier)).not.toBeInTheDocument();
  });
});

describe("Log a walk-in: refusals and rules", () => {
  it("Each_field_error_is_under_its_field", async () => {
    const errors = { "newCustomer.phone": "Not a valid phone number.", "newCustomer.email": "Not a valid email address." };
    const app = await openDialog({ failing: [failure("POST", start, 400, "validation-failed", { errors })] });
    await typeNew({ "First name": "Alex", Phone: "(555) 010-0077", Email: "alex@example.com" });
    await save();
    expect(await inside().findByText("Check this number: no phone can have it.")).toBeInTheDocument();
    expect(inside().getByText("Enter a whole email address.")).toBeInTheDocument();
    await waitFor(() => {
      expect(field("Phone")).toHaveFocus();
    });
    await noAxeViolations();
    await user().type(field("Phone"), "8");
    expect(inside().queryByText("Check this number: no phone can have it.")).not.toBeInTheDocument();
    expect(posts(app)).toHaveLength(1);
  });

  it("A_customer_who_is_gone_can_be_replaced", async () => {
    const app = await openDialog();
    await choose();
    app.crm.state.customers.customers = [casey];
    await save();
    expect(await inside().findByText("This customer is no longer in DealerDynamo. Choose another.")).toBeInTheDocument();
    await waitFor(() => {
      expect(inside().getByRole("searchbox")).toHaveFocus();
    });
    await noAxeViolations();
  });

  it("Anything_else_says_it_was_not_logged_and_keeps_what_was_typed", async () => {
    const app = await openDialog({ failing: [failure("POST", start, 503, "service-unavailable"), failure("POST", start, 400, "validation-failed", { errors: { upType: "Must be one of Fresh, BeBack, Appointment." } })] });
    await typeNew({ "First name": "Alex" });
    await save();
    expect(await inside().findByText("The walk-in was not logged.")).toBeInTheDocument();
    expect(inside().getByText("DealerDynamo is busy. Try again in a minute.")).toBeInTheDocument();
    expect(field("First name")).toHaveValue("Alex");
    await noAxeViolations();
    await save();
    expect(await inside().findByText("Something went wrong. Try again.")).toBeInTheDocument();
    expect(posts(app)).toHaveLength(2);
  });

  it.each([
    ["403", "nowhere", [crmStore({ ...exampleStore, permissions: ["lead.read"] })]],
    ["404", "at_this_store", [crmStore({ ...exampleStore, permissions: ["lead.read"] }), crmStore({ rooftopId: crmStoreIds.bay, name: "Zulu Motors" })]],
  ])("A_%s_because_the_right_went_%s_leaves_only_Close_and_reads_who_I_am", async (_code, _where, next) => {
    const app = await openDialog();
    await typeNew({ "First name": "Alex" });
    const before = meReads(app);
    app.setStores(next);
    await save();
    expect(await inside().findByText(forbidden)).toBeInTheDocument();
    expect(inside().getAllByRole("button").map((b) => b.textContent)).toEqual(["Close"]);
    await waitFor(() => {
      expect(meReads(app)).toBe(before + 1);
    });
    await noAxeViolations();
    await user().click(press("Close"));
    await waitFor(() => {
      expect(hereHeading()).toHaveFocus();
    });
    expect(screen.queryByRole("button", { name: "Log a walk-in" })).not.toBeInTheDocument();
    expect(posts(app)).toHaveLength(1);
  });

  it("Losing_lead_write_with_the_dialog_open_leaves_only_Close", async () => {
    const app = await openDialog({ extra: <ReadMeAgain /> });
    app.setStores([crmStore({ ...exampleStore, permissions: salespersonCodes.filter((c) => c !== "lead.write") })]);
    readMe();
    expect(await inside().findByText(forbidden)).toBeInTheDocument();
    expect(inside().getAllByRole("button").map((b) => b.textContent)).toEqual(["Close"]);
  });

  it("Only_lead_write_shows_the_button", async () => {
    openFloor([], { stores: [crmStore({ ...exampleStore, permissions: ["lead.read", "customer.read"] })] });
    await floorShown();
    expect(screen.queryByRole("button", { name: "Log a walk-in" })).not.toBeInTheDocument();
  });

  it("Two_presses_send_one_and_nothing_closes_the_dialog_meanwhile", async () => {
    const app = await openDialog();
    await typeNew({ "First name": "Alex" });
    const held = app.crm.hold("POST", start);
    act(() => {
      press("Log walk-in").click();
      press("Log walk-in").click();
    });
    await held.arrived;
    const u = user();
    await u.keyboard("{Escape}");
    await u.click(press("Cancel"));
    await u.type(field("First name"), "ander");
    expect(field("First name")).toHaveValue("Alex");
    // Nor can what is being sent be changed on screen.
    for (const name of ["Be-back", "Someone else", "Find a customer"]) await u.click(radio(name));
    for (const name of ["Fresh", "Next up: Morgan Example", "New customer"]) expect(radio(name)).toBeChecked();
    held.release();
    await closed();
    expect(posts(app)).toHaveLength(1);
  });

  it("My_own_visit_shown_by_a_read_during_the_save_is_not_someone_who_was_here", async () => {
    const app = await openDialog();
    await choose();
    const held = app.crm.hold("POST", start);
    await save();
    await held.arrived;
    // The server has done it, and a read says so before the answer comes.
    app.crm.state.showroom.visits[storeId] = [visitOfJordan()];
    comeBack();
    await waitFor(() => {
      expect(document.querySelectorAll("[data-row]")).toHaveLength(1);
    });
    expect(inside().queryByText(/already in the showroom/)).not.toBeInTheDocument();
    expect(press("Log walk-in")).toHaveAttribute("aria-disabled", "true");
    held.release();
    await closed();
    expect(posts(app)).toHaveLength(1);
  });

  it("A_store_switch_during_the_save_closes_the_dialog_and_the_answer_names_the_store", async () => {
    const [bay, harbor] = [crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" }), crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" })];
    const app = renderCrmArea("/crm/showroom", { stores: [bay, harbor], crm: { customers: [jordan, casey], showroom: { queues: { [bay.rooftopId]: queueOf(p.morgan, p.riley) } } }, extra: <ReadMeAgain /> });
    await floorShown();
    const u = user();
    await u.click(opener());
    await typeNew({ "First name": "Alex" });
    const held = app.crm.hold("POST", start);
    await save();
    await held.arrived;
    app.account.state.stores = [harbor];
    readMe();
    await closed();
    // Back at the first store while its save still runs: the dialog does not come back by itself, and a second save waits.
    app.account.state.stores = [bay, harbor];
    readMe();
    await u.selectOptions(await screen.findByRole("combobox", { name: "Store" }), "Bay Motors");
    await waitFor(() => {
      expect(here()).toBeInTheDocument();
    });
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    await u.click(opener());
    expect(press("Log walk-in")).toHaveAttribute("aria-disabled", "true");
    await save();
    await u.click(press("Close"));
    await u.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    held.release();
    await waitFor(() => {
      expect(app.crm.state.showroom.visits[bay.rooftopId]).toHaveLength(1);
    });
    await appSettled();
    expect(posts(app)).toHaveLength(1);
    expect(await toast("Bay Motors: Walk-in logged for Morgan Example.")).not.toHaveLength(0);
    expect(visitors(here())).toEqual([]);
  });

  /** A walk-in is being saved at Bay Motors when "Open the showroom" of a visit at Harbor Motors is pressed. */
  async function leftDuringTheSave(failing: ShowroomState["failing"]) {
    const [bay, harbor] = [crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" }), crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" })];
    const app = renderCrmArea("/crm/showroom", { stores: [bay, harbor], crm: { customers: [jordan], showroom: { queues: { [bay.rooftopId]: queueOf(p.morgan, p.riley) }, failing } } });
    await floorShown();
    await waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    await user().click(opener());
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    const held = app.crm.hold("POST", start);
    await save();
    await held.arrived;
    act(() => {
      fakeRealtime().emitCrm("assigned", "crm.showroom.visit_started", { visitId: visitOf(9).id, rooftopId: harbor.rooftopId, salespersonId: p.me, actorUserId: p.avery });
    });
    // No stylesheet here: the page under a dialog takes no clicks, the toasts do.
    await userEvent.setup({ pointerEventsCheck: 0 }).click(screen.getByRole("link", { name: "Open the showroom", hidden: true }));
    await closed();
    expect(screen.getByRole("combobox", { name: "Store" })).toHaveValue(harbor.rooftopId);
    held.release();
    return { app, back: () => user().selectOptions(screen.getByRole("combobox", { name: "Store" }), "Bay Motors") };
  }

  it("Leaving_during_the_save_a_saved_answer_is_still_said", async () => {
    await leftDuringTheSave([]);
    expect(await toast("Bay Motors: Walk-in logged for Morgan Example. An existing customer was used: Jordan Sample.")).not.toHaveLength(0);
  });

  it.each([
    ["nobody_available", failure("POST", start, 409, "no-salesperson-available"), nobody],
    ["lost_access", failure("POST", start, 403, "forbidden"), forbidden],
    ["a_customer_who_is_gone", failure("POST", start, 400, "validation-failed", { errors: { customerId: "No such customer." } }), "This customer is no longer in DealerDynamo. Choose another."],
  ])("Leaving_during_the_save_a_refusal_is_still_said_%s", async (_what, refusal, why) => {
    await leftDuringTheSave([refusal]);
    expect(await toast(`Bay Motors: The walk-in was not logged. ${why}`)).not.toHaveLength(0);
  });

  it("The_answer_is_not_said_to_the_next_person_who_signs_in", async () => {
    const app = await openDialog({ extra: <ReadMeAgain /> });
    await choose();
    const sent = app.crm.hold("POST", start);
    await save();
    await sent.arrived;
    // Logged; then somebody else is found signed in while the list is read again.
    const read = app.crm.hold("GET", paths.open);
    sent.release();
    await read.arrived;
    app.account.state.userId = "00000000-0000-4000-8000-0000000000b2";
    readMe();
    await closed();
    read.release();
    await appSettled();
    expect(posts(app)).toHaveLength(1);
    expect(screen.queryByText(/Walk-in logged/)).not.toBeInTheDocument();
  });

  it("Leaving_during_the_save_an_unclear_answer_is_said_and_asked_about_on_return", async () => {
    const { app, back } = await leftDuringTheSave([failure("POST", start, 500, "server-error", { afterCommit: true })]);
    const [said] = await toast(`Bay Motors: ${unclear}`);
    expect(said).toHaveTextContent(`Problem: Bay Motors: ${unclear}`);
    await back();
    await floorShown();
    await user().click(opener());
    await typeNew({ "First name": "Jo", Email: "customer1@example.com" });
    expect(inside().getByText("Jordan Sample, with Morgan Example, since 10:00 AM")).toBeInTheDocument();
    await save();
    await waitFor(() => {
      expect(inside().getByRole("checkbox")).toHaveFocus();
    });
    expect(posts(app)).toHaveLength(1);
  });

  it("The_store_going_while_the_list_is_read_sends_nothing", async () => {
    const [bay, harbor] = [crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" }), crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" })];
    const app = renderCrmArea("/crm/showroom", { stores: [bay, harbor], crm: { showroom: { queues: { [bay.rooftopId]: queueOf(p.morgan) } } }, extra: <ReadMeAgain /> });
    await floorShown();
    await user().click(opener());
    await typeNew({ "First name": "Alex" });
    const held = app.crm.hold("GET", `/api/showroom/${bay.rooftopId}/open-visits`);
    await save();
    await held.arrived;
    app.account.state.stores = [harbor];
    readMe();
    await closed();
    held.release();
    await appSettled();
    expect(posts(app)).toEqual([]);
    expect(await toast("Bay Motors: The walk-in was not logged.")).not.toHaveLength(0);
  });

  it("At_the_store_s_midnight_the_check_is_for_the_new_day", async () => {
    const clock = movingClock("2026-12-19T04:59:00Z");
    const app = await openDialog({ now: clock.now });
    await choose();
    await clock.pass(90_000);
    await waitFor(() => {
      expect(appointmentReads(app).map((r) => r.query["from"])).toEqual(["2026-12-18T05:00:00.000Z", "2026-12-19T05:00:00.000Z"]);
    });
  });

  it("No_customer_data_in_the_address_history_or_storage", async () => {
    const app = await openDialog();
    await choose();
    await typeNew({ "First name": "Alex", "Last name": "Fictional", Phone: "(555) 010-0077", Email: "alex@example.com" });
    await save();
    await closed();
    const storage = (s: Storage) => Array.from({ length: s.length }, (_, i) => `${s.key(i) ?? ""}=${s.getItem(s.key(i) ?? "") ?? ""}`).join("\n");
    const kept = [...app.locations, window.location.href, JSON.stringify(window.history.state), storage(sessionStorage), storage(localStorage)];
    expect(kept.filter((text) => /Alex|Fictional|Jordan|Sample|0077|alex@/.test(text))).toEqual([]);
  });
});
