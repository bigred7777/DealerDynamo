import { onlineManager } from "@tanstack/react-query";
import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { ReadMeAgain } from "../../../test/ReadMeAgain";
import { renderCrmArea, type CrmAreaResult } from "../../../test/crmArea";
import { comeBack, failure, floorShown, gets, heldLimits, here, hereHeading, meReads, noAxeViolations, noZoneStore, openFloor, paths, returnToWindow, storeId, visitors, writes } from "../../../test/crmShowroomPage";
import { appointment, crmStore, crmStoreIds, exampleStore, managerCodes, salespersonCodes } from "../../../test/fixtures/crm";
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
const earlierTry = "That is about an earlier try, before you changed the walk-in. Check who is in the showroom before you log it again.";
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
    expect(posts(app).map((r) => r.body)).toEqual([{ rooftopId: storeId, customerId: jordan.id, newCustomer: null, upType: "Fresh", salespersonId: null, clientKey: expect.any(String) as string }]);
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
      { rooftopId: storeId, customerId: null, newCustomer: { firstName: "Alex", lastName: null, phone: "(555) 010-0077", email: "alex@example.com" }, upType: "BeBack", salespersonId: null, clientKey: expect.any(String) as string },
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

// CRM return visits design 5.1; what the stop offers is in AlreadyHere.test.tsx.
describe("Log a walk-in: already in the showroom", () => {
  const already = "Riley Example has been with this customer since 9:50 AM.";
  const stopped = () => {
    expect(inside().queryByRole("button", { name: "Log walk-in" })).not.toBeInTheDocument();
    expect(inside().queryByRole("radio", { name: "Fresh" })).not.toBeInTheDocument();
  };

  it("Already_here_cannot_be_logged_and_shows_the_visit", async () => {
    const app = await openDialog({ visits: [visitOf(5, { arrivedAt: "2026-12-18T14:00:00Z" }), visitOfJordan()] });
    await choose();
    expect(inside().getByText(already)).toBeInTheDocument();
    stopped();
    await noAxeViolations();
    await user().click(press("Show the visit"));
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "End visit: Jordan Sample" })).toHaveFocus();
    });
    expect(writes(app)).toEqual([]);
  });

  it("Another_customer_can_be_chosen_and_what_was_chosen_below_comes_back", async () => {
    await openDialog({ visits: [visitOfJordan()] });
    await user().click(radio("Be-back"));
    await choose();
    stopped();
    await user().click(press("Choose another customer"));
    expect(radio("Be-back")).toBeChecked();
    expect(press("Log walk-in")).toBeInTheDocument();
    expect(inside().queryByText(already)).not.toBeInTheDocument();
  });

  it("Another_greeter_logged_them_a_moment_ago_the_server_stops_it", async () => {
    const app = await openDialog();
    await choose();
    app.crm.state.showroom.visits[storeId] = [visitOfJordan()];
    await save();
    expect(await inside().findByText(already)).toBeInTheDocument();
    stopped();
    await waitFor(() => {
      expect(press("Tell Riley Example the customer is waiting")).toHaveFocus();
    });
    await noAxeViolations();
    expect(posts(app)).toHaveLength(1);
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(1);
  });

  it("A_typed_person_who_is_a_customer_who_is_here_is_stopped_until_they_are_changed", async () => {
    const app = await openDialog({ visits: [visitOfJordan()] });
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    await save();
    expect(await inside().findByText(already)).toBeInTheDocument();
    expect(inside().getByText("They are already a customer: Jordan Sample.")).toBeInTheDocument();
    stopped();
    await noAxeViolations();
    await user().clear(field("Email"));
    expect(inside().queryByText(already)).not.toBeInTheDocument();
    await save();
    await closed();
    expect(posts(app)).toHaveLength(2);
  });

  it("The_same_name_is_not_said_twice", async () => {
    await openDialog({ visits: [visitOfJordan()] });
    await typeNew({ "First name": "Jordan", "Last name": "sample", Email: "customer1@example.com" });
    await save();
    expect(await inside().findByText(already)).toBeInTheDocument();
    expect(inside().queryByText(/^They are already a customer/)).not.toBeInTheDocument();
    expect(inside().queryByText(/^Someone named/)).not.toBeInTheDocument();
  });

  it("Refused_and_the_list_cannot_be_read_it_still_says_who_has_them", async () => {
    const app = await openDialog();
    await choose();
    app.crm.state.showroom.visits[storeId] = [visitOfJordan()];
    app.crm.state.showroom.failing = [failure("GET", "/open-visits", 503, "service-unavailable")];
    await save();
    // From the refusal's own ids, with the name from the queue.
    expect(await inside().findByText(already)).toBeInTheDocument();
    stopped();
  });

  it("A_refusal_whose_fields_are_missing_is_only_not_logged", async () => {
    await openDialog({ failing: [failure("POST", start, 409, "customer-already-in-showroom")] });
    await choose();
    await save();
    expect(await inside().findByText("The walk-in was not logged.")).toBeInTheDocument();
    expect(press("Log walk-in")).toBeInTheDocument();
  });

  it("When_the_visit_ends_it_says_so_and_the_walk_in_can_be_logged", async () => {
    const app = await openDialog({ visits: [visitOfJordan()] });
    await choose();
    stopped();
    app.crm.state.showroom.visits[storeId] = [visitOfJordan({ departedAt: "2026-12-18T15:00:00Z", outcome: "Sold" })];
    await returnToWindow();
    expect(inside().getByText("The visit has ended. You can log the walk-in now.")).toBeInTheDocument();
    expect(dialog().contains(document.activeElement)).toBe(true);
    await noAxeViolations();
    await save();
    await closed();
    expect(posts(app)).toHaveLength(1);
  });

  it("At_a_store_with_no_time_zone_a_visit_of_any_day_stops", async () => {
    await openDialog({ stores: [noZoneStore], visits: [visitOfJordan({ arrivedAt: "2026-12-10T15:00:00Z" })] });
    await choose();
    stopped();
    expect(inside().getByText(/^Riley Example has been with this customer since 10 Dec 2026, /)).toBeInTheDocument();
  });
});

// CRM return visits design 5.2.
describe("Log a walk-in: back on a later day", () => {
  const yesterday = visitOfJordan({ arrivedAt: "2026-12-17T22:40:00Z" });
  const said = "Walk-in logged for Morgan Example. Their visit of 17 Dec 2026 was still open and has been ended.";

  it("An_earlier_day_s_visit_does_not_stop_and_the_toast_says_it_was_ended", async () => {
    const app = await openDialog({ visits: [yesterday] });
    await choose();
    expect(inside().queryByText(/has been with this customer/)).not.toBeInTheDocument();
    await save();
    await closed();
    expect(await toast(said)).not.toHaveLength(0);
    await noAxeViolations();
    expect(visitors(here())).toEqual(["Jordan Sample"]);
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(2);
  });

  it("A_visit_the_page_did_not_know_is_said_without_its_day", async () => {
    const app = await openDialog();
    await choose();
    app.crm.state.showroom.visits[storeId] = [yesterday];
    await save();
    await closed();
    expect(await toast("Walk-in logged for Morgan Example. Their earlier visit was still open and has been ended.")).not.toHaveLength(0);
  });

  it("A_retry_after_an_unclear_answer_says_it_too", async () => {
    const app = await openDialog({ visits: [yesterday], failing: [failure("POST", start, 500, "server-error", { afterCommit: true })] });
    await choose();
    await save();
    await inside().findByText(unclear);
    await save();
    await closed();
    expect(await toast(said)).not.toHaveLength(0);
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(2);
  });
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

  it("Saved_but_the_list_could_not_be_read_names_nobody", async () => {
    const app = await openDialog();
    await typeNew({ "First name": "J", Email: "customer1@example.com" });
    app.crm.state.showroom.failing = [failure("GET", "/open-visits", 503, "service-unavailable")];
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

// CRM return visits design 5.4.
describe("Log a walk-in: an unclear outcome and the retry key", () => {
  const lost = (status = 500) => failure("POST", start, status, "server-error", { afterCommit: true });
  const never = () => failure("POST", start, 502, "bad-gateway");
  const again = "The list was read again. You can press Log walk-in again: the visit is not logged twice.";
  const keys = (app: CrmAreaResult) => posts(app).map((r) => (r.body as { clientKey?: string }).clientKey ?? "");
  const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

  it.each([
    ["a_500", 500],
    ["no_answer", 0],
  ])("After_%s_the_same_key_is_sent_again_and_it_is_one_visit", async (_what, status) => {
    const app = await openDialog({ failing: [lost(status)] });
    await choose();
    await user().click(radio("Be-back"));
    await save();
    expect(await inside().findByText(unclear)).toBeInTheDocument();
    expect(inside().getByText(again)).toBeInTheDocument();
    // The visit in the list is this very try's: it stops nobody.
    expect(document.querySelector("[data-row]")).toHaveTextContent("Jordan Sample");
    expect(inside().queryByText(/has been with this customer/)).not.toBeInTheDocument();
    expect(radio("Be-back")).toBeChecked();
    await noAxeViolations();
    await save();
    await closed();
    expect(await toast("Walk-in logged for Morgan Example.")).not.toHaveLength(0);
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(1);
    const [first = "", second] = keys(app);
    expect(first).toMatch(uuid);
    expect(second).toBe(first);
  });

  // Final review B, m1.
  it.each([
    ["ended_since", 0, "This walk-in was logged earlier, and that visit has since ended. If the customer is here, log a new walk-in."],
    ["maybe_cut_off_from_a_long_list", maxOpenVisits + 1, "Walk-in logged."],
  ])("Sent_again_when_the_first_try_s_visit_has_%s", async (_what, others, text) => {
    const app = await openDialog({ failing: [lost()] });
    await choose();
    await save();
    await inside().findByText(again);
    const visits = app.crm.state.showroom.visits[storeId] ?? [];
    app.crm.state.showroom.visits[storeId] = [
      ...visits.map((v) => ({ ...v, departedAt: "2026-12-18T15:00:00Z", outcome: "Sold" })),
      ...Array.from({ length: others }, (_, i) => visitOf(i + 100)),
    ];
    const reads = gets(app, paths.open).length;
    await save();
    await closed();
    expect(await toast(text)).not.toHaveLength(0);
    expect(gets(app, paths.open).length).toBeGreaterThan(reads);
    expect(posts(app)).toHaveLength(2);
  }, 30_000);

  // Final review B, I2.
  it("A_save_that_is_never_answered_lets_go_after_its_time_limit_and_the_next_one_goes_through", async () => {
    const limits = heldLimits();
    const app = await openDialog();
    await choose();
    app.crm.hold("POST", start);
    await save();
    await waitFor(() => {
      expect(posts(app)).toHaveLength(1);
    });
    limits.pass();
    expect(await inside().findByText(unclear)).toBeInTheDocument();
    expect(await inside().findByText(again)).toBeInTheDocument();
    await save();
    await closed();
    expect(new Set(keys(app)).size).toBe(1);
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(1);
  });

  it("When_the_list_is_not_answered_either_it_says_so_and_lets_go", async () => {
    const limits = heldLimits();
    const app = await openDialog();
    await choose();
    app.crm.hold("POST", start);
    await save();
    await waitFor(() => {
      expect(posts(app)).toHaveLength(1);
    });
    const read = app.crm.hold("GET", paths.open);
    limits.pass();
    await read.arrived;
    limits.pass();
    expect(await inside().findByText(notRead)).toBeInTheDocument();
    expect(press("Log walk-in")).not.toHaveAttribute("aria-disabled");
    // Answered late, it is said.
    read.release();
    expect(await inside().findByText(again)).toBeInTheDocument();
  });

  it("On_a_page_without_https_a_walk_in_is_logged_too", async () => {
    // As browsers do there: `crypto.randomUUID` does not exist.
    vi.stubGlobal("crypto", { getRandomValues: crypto.getRandomValues.bind(crypto), subtle: crypto.subtle });
    const app = await openDialog();
    await choose();
    await save();
    await closed();
    expect(keys(app)).toEqual([expect.stringMatching(uuid)]);
    vi.unstubAllGlobals();
  });

  it("A_typed_person_s_own_visit_raises_no_name_warning_and_is_one_visit", async () => {
    const app = await openDialog({ failing: [lost()] });
    await typeNew({ "First name": "Alex", "Last name": "Fictional" });
    await save();
    await inside().findByText(unclear);
    expect(inside().queryByText(/^Someone named/)).not.toBeInTheDocument();
    expect(inside().queryByRole("checkbox")).not.toBeInTheDocument();
    await save();
    await closed();
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(1);
  });

  it("When_the_first_try_took_the_last_one_available_the_second_press_still_finds_it", async () => {
    const app = await openDialog({ queue: queueOf(p.morgan), failing: [lost()] });
    await typeNew({ "First name": "Alex" });
    await save();
    await inside().findByText(again);
    // Nobody is available any more, because of this very try.
    expect(radio("Next up")).toBeChecked();
    expect(inside().queryByText(nobody)).not.toBeInTheDocument();
    await save();
    await closed();
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(1);
    expect(new Set(keys(app)).size).toBe(1);
  });

  it("A_refusal_before_the_server_looked_leaves_the_first_try_unclear", async () => {
    const app = await openDialog({ failing: [lost(), failure("POST", start, 503, "service-unavailable")] });
    await choose();
    await save();
    await inside().findByText(again);
    await save();
    expect(await inside().findByText("DealerDynamo is busy. Try again in a minute.")).toBeInTheDocument();
    expect(inside().queryByText(/has been with this customer/)).not.toBeInTheDocument();
    await save();
    await closed();
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(1);
  });

  it("A_try_that_never_arrived_is_logged_by_the_second_press", async () => {
    const app = await openDialog({ failing: [never()] });
    await choose();
    await save();
    await inside().findByText(again);
    // The floor too: read once with the page, and again now (the queue also when the dialog opened).
    expect(gets(app, paths.board)).toHaveLength(2);
    expect(gets(app, paths.queue)).toHaveLength(3);
    await save();
    await closed();
    expect(visitors(here())).toEqual(["Jordan Sample"]);
    expect(new Set(keys(app)).size).toBe(1);
  });

  it("Somebody_else_s_visit_after_an_unclear_try_is_found_by_the_server", async () => {
    const app = await openDialog({ failing: [never()] });
    await choose();
    await save();
    await inside().findByText(unclear);
    app.crm.state.showroom.visits[storeId] = [visitOfJordan()];
    await save();
    expect(await inside().findByText("Riley Example has been with this customer since 9:50 AM.")).toBeInTheDocument();
    expect(inside().queryByText(unclear)).not.toBeInTheDocument();
  });

  it("Anything_changed_after_an_unclear_try_makes_a_new_key", async () => {
    const app = await openDialog({ failing: [never(), never(), never(), never()] });
    await typeNew({ "First name": "Alex" });
    await save();
    await inside().findByText(again);
    await user().type(field("First name"), "a");
    expect(inside().getByText(unclear)).toBeInTheDocument();
    expect(inside().queryByText(again)).not.toBeInTheDocument();
    // Task 5 review, m1: said before the changed one is sent, not only once it was refused.
    expect(inside().getByText(earlierTry)).toBeInTheDocument();
    await noAxeViolations();
    await save();
    await inside().findByText(again);
    expect(inside().queryByText(earlierTry)).not.toBeInTheDocument();
    await user().click(radio("Be-back"));
    await save();
    await inside().findByText(again);
    await user().click(radio("Someone else"));
    await user().selectOptions(picker(), p.riley);
    await save();
    await inside().findByText(again);
    await save();
    await closed();
    const sent = keys(app);
    expect(sent).toHaveLength(5);
    expect(new Set(sent.slice(0, 4)).size).toBe(4);
    expect(sent[4]).toBe(sent[3]);
  });

  it("A_changed_reason_after_a_lost_answer_is_stopped_by_the_first_visit_and_not_lost_silently", async () => {
    const app = await openDialog({ failing: [lost()] });
    await choose();
    await save();
    await inside().findByText(unclear);
    await user().click(radio("Be-back"));
    expect(inside().getByText("Morgan Example has been with this customer since 10:00 AM.")).toBeInTheDocument();
    expect(dialog().contains(document.activeElement)).toBe(true);
    expect(posts(app)).toHaveLength(1);
  });

  it("An_unclear_try_keeps_its_key_when_an_edited_one_was_refused_in_between", async () => {
    const app = await openDialog({ failing: [lost(), failure("POST", start, 503, "service-unavailable")] });
    await typeNew({ "First name": "Alex" });
    await save();
    await inside().findByText(again);
    await user().type(field("Phone"), "(555) 010-0077");
    await save();
    expect(await inside().findByText("DealerDynamo is busy. Try again in a minute.")).toBeInTheDocument();
    // The first try is still open, and it says which one is meant.
    expect(inside().getByText(unclear)).toBeInTheDocument();
    expect(inside().getByText(earlierTry)).toBeInTheDocument();
    await noAxeViolations();
    await user().clear(field("Phone"));
    expect(inside().getByText(again)).toBeInTheDocument();
    await save();
    await closed();
    expect(app.crm.state.showroom.visits[storeId]).toHaveLength(1);
    const sent = keys(app);
    expect(sent).toHaveLength(3);
    expect(sent[2]).toBe(sent[0]);
    expect(sent[1]).not.toBe(sent[0]);
  });

  // Task 4 review, m5.
  it("Beside_a_refused_later_try_it_says_that_the_list_could_not_be_read", async () => {
    await openDialog({ failing: [never(), failure("GET", "/open-visits", 503, "service-unavailable", { times: 9 }), failure("POST", start, 503, "service-unavailable")] });
    await typeNew({ "First name": "Alex" });
    await save();
    expect(await inside().findByText(notRead)).toBeInTheDocument();
    await user().type(field("Phone"), "(555) 010-0077");
    await save();
    expect(await inside().findByText("The walk-in was not logged.")).toBeInTheDocument();
    for (const text of [unclear, earlierTry, notRead]) expect(inside().getByText(text)).toBeInTheDocument();
    await noAxeViolations();
  });

  // Task 4 review, m4.
  it("During_a_handover_started_from_the_list_it_says_why_it_waits", async () => {
    const manager = crmStore({ ...exampleStore, permissions: managerCodes });
    const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" });
    const app = openFloor([visitOfJordan()], { stores: [manager, harbor], crm: { customers: [jordan, casey] }, showroom: { queues: { [storeId]: queueOf([p.riley, "WithCustomer"], p.morgan, p.avery) } } });
    await floorShown();
    const held = app.crm.hold("POST", `/api/showroom/visits/${visitOfJordan().id}/handover`);
    await user().click(screen.getByRole("button", { name: "Hand to the next person up: Jordan Sample" }));
    await user().click(within(screen.getByRole("dialog")).getByRole("button", { name: "Hand over" }));
    await held.arrived;
    // To another store and back: the dialog has gone, and the handover still runs.
    for (const store of [harbor.rooftopId, storeId]) {
      fireEvent.change(screen.getByRole("combobox", { name: "Store", hidden: true }), { target: { value: store } });
    }
    await closed();
    await user().click(opener());
    await typeNew({ "First name": "Alex" });
    const waits = "Another change at this store is still being saved.";
    expect(inside().getByText(waits)).toBeInTheDocument();
    expect(press("Log walk-in")).toHaveAttribute("aria-disabled", "true");
    await save();
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    await waitFor(() => {
      expect(inside().queryByText(waits)).not.toBeInTheDocument();
    });
    expect(posts(app)).toEqual([]);
    await save();
    await closed();
    expect(posts(app)).toHaveLength(1);
  });

  it("Two_unclear_tries_each_keep_their_key", async () => {
    const app = await openDialog({ failing: [never(), never(), never()] });
    await typeNew({ "First name": "Alex" });
    await save();
    await inside().findByText(again);
    await user().click(radio("Be-back"));
    await save();
    await inside().findByText(again);
    await user().click(radio("Fresh"));
    expect(inside().getByText(again)).toBeInTheDocument();
    await save();
    await inside().findByText(again);
    await user().click(radio("Be-back"));
    await save();
    await closed();
    const sent = keys(app);
    expect([sent[2], sent[3]]).toEqual([sent[0], sent[1]]);
  });

  it("Another_customer_does_not_get_the_reason_and_salesperson_of_an_unclear_try", async () => {
    const app = await openDialog({ appointments: [booked()], failing: [never()] });
    await choose();
    expect(radio("Appointment")).toBeChecked();
    await save();
    await inside().findByText(again);
    await user().click(press("Choose another customer"));
    await choose("Casey Placeholder");
    expect(radio("Fresh")).toBeChecked();
    expect(radio("Next up: Morgan Example")).toBeChecked();
    // Still not known of the first one.
    expect(inside().getByText(unclear)).toBeInTheDocument();
    await save();
    await closed();
    expect(posts(app)[1]?.body).toMatchObject({ customerId: casey.id, upType: "Fresh", salespersonId: null });
  });

  it("The_unclear_notice_wins_over_the_visit_that_ended", async () => {
    const app = await openDialog({ visits: [visitOfJordan()] });
    await choose();
    app.crm.state.showroom.visits[storeId] = [visitOfJordan({ departedAt: "2026-12-18T15:00:00Z", outcome: "Sold" })];
    await returnToWindow();
    const ended = "The visit has ended. You can log the walk-in now.";
    expect(inside().getByText(ended)).toBeInTheDocument();
    app.crm.state.showroom.failing = [never()];
    await save();
    expect(await inside().findByText(unclear)).toBeInTheDocument();
    expect(inside().queryByText(ended)).not.toBeInTheDocument();
  });

  it("A_poll_from_before_the_refusal_does_not_say_the_visit_has_ended", async () => {
    const app = await openDialog();
    await choose();
    const held = app.crm.hold("POST", start);
    await save();
    await held.arrived;
    // Read during the save: they were not here yet.
    const reads = gets(app, paths.open).length;
    comeBack();
    await waitFor(() => {
      expect(gets(app, paths.open).length).toBeGreaterThan(reads);
    });
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 50));
    });
    app.crm.state.showroom.visits[storeId] = [visitOfJordan()];
    app.crm.state.showroom.failing = [failure("GET", "/open-visits", 503, "service-unavailable")];
    held.release();
    expect(await inside().findByText("Riley Example has been with this customer since 9:50 AM.")).toBeInTheDocument();
    expect(inside().queryByText(/^The visit has ended/)).not.toBeInTheDocument();
  });

  it("A_changed_name_after_a_lost_answer_is_warned_about_the_first_visit", async () => {
    await openDialog({ failing: [lost()] });
    await typeNew({ "First name": "Alex", "Last name": "Fictional" });
    await save();
    await inside().findByText(unclear);
    await user().type(field("Phone"), "(555) 010-0077");
    expect(inside().getByText("Someone named Alex Fictional is in the showroom already. Check before you log this walk-in.")).toBeInTheDocument();
  });

  it("Opened_again_it_has_a_new_key_and_asks_nothing", async () => {
    const app = await openDialog({ failing: [never()] });
    await typeNew({ "First name": "Alex" });
    await save();
    await inside().findByText(unclear);
    await user().click(press("Cancel"));
    await closed();
    await user().click(opener());
    await typeNew({ "First name": "Alex" });
    expect(inside().queryByText(unclear)).not.toBeInTheDocument();
    await save();
    await closed();
    expect(new Set(keys(app)).size).toBe(2);
  });

  it("A_key_that_is_refused_is_said_in_our_words_and_replaced", async () => {
    const app = await openDialog({ failing: [failure("POST", start, 409, "conflict", { title: "This walk-in's key belongs to another visit." })] });
    await choose();
    await save();
    expect(await inside().findByText("The walk-in was not logged.")).toBeInTheDocument();
    expect(inside().getByText("Try again.")).toBeInTheDocument();
    expect(inside().queryByText(/key/)).not.toBeInTheDocument();
    await save();
    await closed();
    expect(new Set(keys(app)).size).toBe(2);
  });

  it("A_failed_re_read_is_not_said_to_be_a_read", async () => {
    const app = await openDialog();
    await choose();
    app.crm.state.showroom.failing = [lost(), failure("GET", "/open-visits", 503, "service-unavailable")];
    await save();
    expect(await inside().findByText(notRead)).toBeInTheDocument();
    expect(inside().queryByText(/was read again/)).not.toBeInTheDocument();
    await returnToWindow();
    expect(inside().getByText(again)).toBeInTheDocument();
    expect(inside().queryByText(notRead)).not.toBeInTheDocument();
  });

  it("Offline_it_does_not_claim_the_list_was_read_again", async () => {
    const app = await openDialog({ failing: [lost(0)] });
    await choose();
    onlineManager.setOnline(false);
    await save();
    expect(await inside().findByText(unclear)).toBeInTheDocument();
    expect(inside().getByText(notRead)).toBeInTheDocument();
    expect(inside().queryByText(/was read again/)).not.toBeInTheDocument();
    await noAxeViolations();
    act(() => {
      onlineManager.setOnline(true);
    });
    expect(await inside().findByText(again)).toBeInTheDocument();
    expect(posts(app)).toHaveLength(1);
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
    // The fake does its work once it is let go.
    app.crm.state.showroom.visits[storeId] = [];
    expect(inside().queryByText(/has been with this customer/)).not.toBeInTheDocument();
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
  async function leftDuringTheSave(failing: ShowroomState["failing"], visits: BoardVisit[] = []) {
    const [bay, harbor] = [crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" }), crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" })];
    const app = renderCrmArea("/crm/showroom", { stores: [bay, harbor], crm: { customers: [jordan], showroom: { queues: { [bay.rooftopId]: queueOf(p.morgan, p.riley) }, visits: { [bay.rooftopId]: visits }, failing } } });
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

  it("Leaving_during_the_save_an_unclear_answer_is_said", async () => {
    await leftDuringTheSave([failure("POST", start, 500, "server-error", { afterCommit: true })]);
    const [said] = await toast(`Bay Motors: ${unclear}`);
    expect(said).toHaveTextContent(`Problem: Bay Motors: ${unclear}`);
  });

  it("Leaving_during_the_save_a_customer_who_is_here_is_still_said", async () => {
    await leftDuringTheSave([], [visitOfJordan()]);
    expect(await toast("Bay Motors: The walk-in was not logged. Riley Example has been with this customer since 9:50 AM.")).not.toHaveLength(0);
  });

  it("At_the_store_s_midnight_the_check_is_for_the_new_day", async () => {
    // Only the page's tick is on a fake timer: the search and the choice wait for nothing but the machine (final review B, m5).
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    let at = "2026-12-19T04:59:00Z";
    const app = await openDialog({ now: () => new Date(at) });
    await choose();
    at = "2026-12-19T05:00:30Z";
    act(() => {
      vi.advanceTimersByTime(30_000);
    });
    await waitFor(() => {
      expect(appointmentReads(app).map((r) => r.query["from"])).toEqual(["2026-12-18T05:00:00.000Z", "2026-12-19T05:00:00.000Z"]);
    });
  }, 30_000);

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
