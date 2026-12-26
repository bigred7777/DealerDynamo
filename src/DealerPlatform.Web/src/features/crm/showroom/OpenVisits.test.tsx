import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { crmStore, crmStoreIds, exampleStore, managerCodes } from "../../../test/fixtures/crm";
import { maxOpenVisits, queueOf, showroomPeople as p, visitOf, type BoardVisit, type ShowroomState } from "../../../test/fixtures/crmShowroom";
import { ReadMeAgain } from "../../../test/ReadMeAgain";
import type { CrmAreaResult } from "../../../test/crmArea";
import { appSettled } from "../../../test/settled";
import { failure, floorShown, gets, heldLimits, here, hereHeading, left, meReads, movingClock, noAxeViolations, noZoneStore, openFloor, paths, returnToWindow, rowOf, rowsOf, storeId, visitors, writes } from "../../../test/crmShowroomPage";

/** "In the showroom now" (CRM showroom design 5.2): every open visit at the store, whatever day it began. All people are made up. */
const jordan = visitOf(1); // 9:25 AM
const taylor = visitOf(2, { arrivedAt: "2026-12-18T14:59:30Z", upType: "BeBack", salespersonId: p.morgan, salespersonName: "Morgan Example" });
const overnight = visitOf(3, { arrivedAt: "2026-12-17T19:10:00Z", upType: "Appointment" });
const endButton = (name: string) => screen.getByRole("button", { name: `End visit: ${name}` });

afterEach(() => {
  vi.useRealTimers();
});

describe("In the showroom now", () => {
  it("Rows_oldest_first_with_type_salesperson_arrival_and_time_in_store", async () => {
    openFloor([taylor, jordan]);
    await floorShown();
    expect(visitors(here())).toEqual(["Jordan Sample", "Taylor Mock"]);
    const first = rowOf(here(), "Jordan Sample");
    for (const text of ["Fresh", "With Riley Example", "9:25 AM", "35 minutes"]) expect(within(first).getByText(text)).toBeInTheDocument();
    const second = rowOf(here(), "Taylor Mock");
    for (const text of ["Be-back", "With Morgan Example", "9:59 AM", "less than a minute"]) expect(within(second).getByText(text)).toBeInTheDocument();
    expect(within(here()).getByText("(2)")).toBeInTheDocument();
    expect(hereHeading()).toHaveTextContent(/^In the showroom now$/);
    expect(document.body.textContent).not.toMatch(/00000000-|rooftop/i);
    await noAxeViolations();
  });

  // Review Focus 2.
  it("A_visit_from_yesterday_shows_its_date_and_can_be_ended", async () => {
    const user = userEvent.setup();
    const app = openFloor([jordan, overnight]);
    await floorShown();
    expect(visitors(here())).toEqual(["Drew Sample", "Jordan Sample"]);
    const row = rowOf(here(), "Drew Sample");
    for (const text of ["Appointment", "17 Dec 2026, 2:10 PM", "since yesterday"]) expect(within(row).getByText(text)).toBeInTheDocument();
    expect(row).not.toHaveTextContent(/\d+ hour/);
    await noAxeViolations();
    await user.click(endButton("Drew Sample"));
    await user.click(screen.getByRole("button", { name: "Sold" }));
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "End visit" }));
    await waitFor(() => {
      expect(visitors(here())).toEqual(["Jordan Sample"]);
    });
    expect(app.crm.state.showroom.visits[exampleStore.rooftopId]?.find((v) => v.id === overnight.id)).toMatchObject({ outcome: "Sold", departedAt: "2026-12-18T15:00:00Z" });
  });

  it("An_older_visit_says_since_its_date", async () => {
    openFloor([visitOf(3, { arrivedAt: "2026-12-16T19:10:00Z" })]);
    await floorShown();
    expect(within(here()).getByText("since 16 Dec 2026")).toBeInTheDocument();
    await noAxeViolations();
  });

  // Review Focus 2.
  it("At_a_store_with_no_time_zone_visits_and_queue_work_and_no_board_request_is_made", async () => {
    const user = userEvent.setup();
    const app = openFloor([jordan, overnight], { stores: [noZoneStore], showroom: { queues: { [exampleStore.rooftopId]: queueOf([p.riley, "WithCustomer"], p.morgan) } } });
    await floorShown();
    expect(screen.getByText("This store has no time zone set. Times are in your own time zone.")).toBeInTheDocument();
    expect(screen.getByText("Next up: Morgan Example")).toBeInTheDocument();
    expect(visitors(here())).toEqual(["Drew Sample", "Jordan Sample"]);
    const earlier = screen.getByRole("region", { name: "Earlier visits" });
    expect(earlier).toHaveTextContent("This store has no time zone set, so the list of earlier visits cannot be worked out. DealerDynamo sets it: contact DealerDynamo support.");
    expect(within(earlier).queryByLabelText("Day")).not.toBeInTheDocument();
    await noAxeViolations();
    await user.click(endButton("Drew Sample"));
    await user.type(screen.getByRole("textbox", { name: /Outcome/ }), "Sold");
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "End visit" }));
    await waitFor(() => {
      expect(visitors(here())).toEqual(["Jordan Sample"]);
    });
    // No list of a day exists here, so none is named.
    expect(screen.getAllByText("Visit ended.")).not.toHaveLength(0);
    expect(screen.queryByText(/It is listed under/)).not.toBeInTheDocument();
    await returnToWindow();
    expect(gets(app, paths.board)).toEqual([]);
  });

  it("Time_in_store_moves_on_with_the_clock", async () => {
    const clock = movingClock("2026-12-18T15:00:00Z");
    openFloor([jordan], { now: clock.now });
    await floorShown();
    expect(here()).toHaveTextContent("35 minutes");
    await clock.pass(61_000);
    expect(here()).toHaveTextContent("36 minutes");
  });

  it("At_the_store_s_midnight_the_header_the_day_and_since_yesterday_change_together", async () => {
    // 11:59 PM in New York on the 18th; the viewer is in Los Angeles, where it is 8:59 PM.
    const clock = movingClock("2026-12-19T04:59:00Z");
    const app = openFloor([visitOf(1, { arrivedAt: "2026-12-19T04:50:00Z" })], { now: clock.now, viewerZone: "America/Los_Angeles", showroom: { clock: "2026-12-19T05:01:00Z" } });
    await floorShown();
    expect(screen.getByText("Example Motors, 18 Dec 2026")).toBeInTheDocument();
    expect(screen.getByText("Times are in Eastern Time, the store's time zone.")).toBeInTheDocument();
    expect(here()).toHaveTextContent("9 minutes");
    await clock.pass(90_000);
    expect(screen.getByText("Example Motors, 19 Dec 2026")).toBeInTheDocument();
    expect(here()).toHaveTextContent("18 Dec 2026, 11:50 PM");
    expect(here()).toHaveTextContent("since yesterday");
    expect(left("19 Dec 2026")).toBeInTheDocument();
    await waitFor(() => {
      expect(gets(app, paths.board).at(-1)?.query).toEqual({ date: "2026-12-19" });
    });
  });

  it("More_says_only_the_200_most_recent", async () => {
    openFloor(Array.from({ length: maxOpenVisits + 1 }, (_, i) => visitOf(i + 1, { arrivedAt: new Date(Date.UTC(2026, 11, 18, 10, i)).toISOString() })));
    await floorShown();
    expect(within(here()).getByText("Only the 200 most recent open visits are shown.")).toBeInTheDocument();
    expect(rowsOf(here())).toHaveLength(maxOpenVisits);
    // Not a count of who is here.
    expect(within(here()).queryByText("(200)")).not.toBeInTheDocument();
    await noAxeViolations(here());
  }, 30_000);

  it("Empty_says_nobody", async () => {
    openFloor([]);
    await floorShown();
    expect(within(here()).getByText("Nobody is in the showroom.")).toBeInTheDocument();
    expect(within(left()).getByText("No visits from this day have ended.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("The_customer_is_a_link_with_customer_read_anywhere_and_text_without", async () => {
    const app = openFloor([jordan], { stores: [crmStore({ ...exampleStore, permissions: ["lead.read"] })] });
    await floorShown();
    expect(within(here()).getByText("Jordan Sample")).toBeInTheDocument();
    expect(within(here()).queryByRole("link")).not.toBeInTheDocument();
    // A reader ends nothing.
    expect(within(here()).queryByRole("button")).not.toBeInTheDocument();
    await noAxeViolations();
    app.unmount();
    openFloor([jordan]);
    await floorShown();
    expect(within(here()).getByRole("link", { name: "Jordan Sample" })).toHaveAttribute("href", `/crm/customers/${jordan.customerId}`);
    expect(endButton("Jordan Sample")).toHaveTextContent(/^End visit$/);
  });

  // Ruling Q3 of Task 5: customers belong to the dealership, so the right to open them at any store is enough.
  it("The_customer_is_a_link_with_customer_read_only_at_another_store", async () => {
    openFloor([jordan], { stores: [crmStore({ ...exampleStore, permissions: ["lead.read"] }), crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", permissions: ["customer.read"] })] });
    await floorShown();
    if (screen.queryByText("Jordan Sample") === null) await userEvent.setup().selectOptions(screen.getByRole("combobox", { name: "Store" }), "Example Motors");
    await floorShown();
    expect(within(here()).getByRole("link", { name: "Jordan Sample" })).toBeInTheDocument();
  });

  it("A_missing_name_or_salesperson_is_said", async () => {
    openFloor([
      visitOf(1, { customerName: null, salespersonId: null, salespersonName: null }),
      visitOf(2, { salespersonName: null, arrivedAt: "2026-12-18T14:30:00Z" }),
    ]);
    await floorShown();
    expect(rowOf(here(), "Customer with no name")).toHaveTextContent("No salesperson");
    expect(rowOf(here(), "Taylor Mock")).toHaveTextContent("With Name unavailable");
    expect(endButton("Customer with no name")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("A_row_that_goes_in_a_re_read_does_not_leave_focus_on_the_body", async () => {
    const app = openFloor([jordan, taylor]);
    await floorShown();
    act(() => {
      endButton("Jordan Sample").focus();
    });
    app.crm.state.showroom.visits[exampleStore.rooftopId] = [taylor];
    await returnToWindow();
    // Never on another customer's button.
    expect(hereHeading()).toHaveFocus();
    app.crm.state.showroom.visits[exampleStore.rooftopId] = [];
    await returnToWindow();
    expect(hereHeading()).toHaveFocus();
  });

  it.each([
    ["the_window", () => fireEvent.focus(window)],
    ["the_tab", () => fireEvent(document, new Event("visibilitychange"))],
  ])("The_clock_is_read_when_%s_comes_back", async (_what, back) => {
    let at = "2026-12-18T15:00:00Z";
    openFloor([jordan], { now: () => new Date(at) });
    await floorShown();
    expect(here()).toHaveTextContent("35 minutes");
    at = "2026-12-18T15:20:00Z";
    back();
    expect(here()).toHaveTextContent("55 minutes");
  });

  it("It_is_read_again_every_minute", async () => {
    const clock = movingClock("2026-12-18T15:00:00Z");
    const app = openFloor([jordan], { now: clock.now });
    await floorShown();
    app.crm.state.showroom.visits[exampleStore.rooftopId] = [jordan, taylor];
    await clock.pass(61_000);
    await waitFor(() => {
      expect(visitors(here())).toEqual(["Jordan Sample", "Taylor Mock"]);
    });
  });
});

describe("Showroom: each part on its own", () => {
  const parts = [
    ["who is here", paths.open, "Loading who is in the showroom", "Who is in the showroom could not be loaded", "The names of the people in the showroom cannot be read right now.", "Who is in the showroom could not be read again. It may have changed.", "In the showroom now"],
    ["the day", paths.board, "Loading the visits", "The visits of this day could not be loaded", "The names on this list cannot be read right now.", "The visits of this day could not be read again. They may have changed.", "Left on 18 Dec 2026"],
  ] as const;
  const gone = visitOf(4, { departedAt: "2026-12-18T14:50:00Z", outcome: "Sold" });

  it.each(parts)("Loading_and_failure_of_%s", async (_part, path, loading, failed, _names, _old, region) => {
    const user = userEvent.setup();
    const app = openFloor([jordan, gone], { showroom: { queues: { [exampleStore.rooftopId]: queueOf(p.riley) }, failing: [failure("GET", path, 500, "server-error", { times: 3 })] } });
    const held = app.crm.hold("GET", path);
    await held.arrived;
    expect(screen.getByRole("status", { name: loading })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    expect(await screen.findByRole("heading", { level: 3, name: failed })).toBeInTheDocument();
    // The other parts are there.
    expect(screen.getByText("Next up: Riley Example")).toBeInTheDocument();
    expect(document.querySelectorAll("[data-row]")).toHaveLength(1);
    await noAxeViolations();
    await user.click(within(screen.getByRole("region", { name: region })).getByRole("button", { name: "Try again" }));
    await waitFor(() => {
      expect(document.querySelectorAll("[data-row]")).toHaveLength(2);
    });
    expect(screen.getByRole("heading", { level: 2, name: region })).toHaveFocus();
  });

  it.each(parts)("A_key_outage_and_a_failed_re_read_of_%s", async (_part, path, _loading, _failed, names, old, region) => {
    const user = userEvent.setup();
    const outage = () => [failure("GET", path, 503, "service-unavailable")];
    const app = openFloor([jordan, gone], { showroom: { failing: outage() } });
    expect(await screen.findByRole("heading", { level: 3, name: names })).toBeInTheDocument();
    expect(screen.getByText("Try again in a few minutes.")).toBeInTheDocument();
    await noAxeViolations();
    expect(gets(app, path)).toHaveLength(1);
    const part = within(screen.getByRole("region", { name: region }));
    await user.click(part.getByRole("button", { name: "Try again" }));
    await floorShown();
    app.crm.state.showroom.failing = outage();
    await returnToWindow();
    expect(part.getByText(old)).toBeInTheDocument();
    expect(document.querySelectorAll("[data-row]")).toHaveLength(2);
    await noAxeViolations();
    await user.click(part.getByRole("button", { name: "Try again" }));
    await waitFor(() => {
      expect(part.queryByText(old)).not.toBeInTheDocument();
    });
    expect(screen.getByRole("heading", { level: 2, name: region })).toHaveFocus();
  });

  it("Lost_access_reads_who_I_am_once_for_the_three_parts", async () => {
    const app = openFloor([jordan]);
    await floorShown();
    const before = meReads(app);
    const refused = { times: 100 };
    app.crm.state.showroom.failing = [paths.open, paths.board, paths.queue].map((path) => failure("GET", path, 403, "forbidden", refused));
    await returnToWindow();
    await returnToWindow();
    expect(gets(app, paths.open).length).toBeGreaterThanOrEqual(3);
    expect(meReads(app)).toBe(before + 1);
  });

  it("After_the_refused_part_has_been_read_again_a_later_loss_is_checked_too", async () => {
    const app = openFloor([jordan]);
    await floorShown();
    const before = meReads(app);
    app.crm.state.showroom.failing = [failure("GET", paths.open, 403, "forbidden", { times: 1 })];
    await returnToWindow();
    expect(meReads(app)).toBe(before + 1);
    // Another part's answer does not count: this one is still refused.
    app.crm.state.showroom.failing = [failure("GET", paths.open, 403, "forbidden", { times: 1 })];
    await returnToWindow();
    expect(meReads(app)).toBe(before + 1);
    await returnToWindow();
    app.crm.state.showroom.failing = [failure("GET", paths.open, 404, "not-found", { times: 2 })];
    await returnToWindow();
    await returnToWindow();
    expect(meReads(app)).toBe(before + 2);
  });

  it("A_store_that_lost_its_time_zone_does_not_hide_a_later_loss_of_access", async () => {
    const app = openFloor([jordan], { showroom: { failing: [failure("GET", paths.board, 409, "no-time-zone", { times: 100 })] } });
    await screen.findByRole("region", { name: "Earlier visits" });
    await appSettled();
    const before = meReads(app);
    app.crm.state.showroom.failing.push(failure("GET", paths.open, 404, "not-found", { times: 100 }));
    await returnToWindow();
    await returnToWindow();
    expect(meReads(app)).toBe(before + 1);
  });
});

// CRM return visits design 5.3.
describe("In the showroom now: handing a visit over", () => {
  const manager = crmStore({ ...exampleStore, permissions: managerCodes });
  const next = "Hand to the next person up";
  const mine = "Take this customer myself";
  const own = visitOf(4, { salespersonId: p.me, salespersonName: "Dana Example" });
  const listReadAgain = "The list was read again. Check who has the customer before you try again.";
  const listNotRead = "We could not read the list again. Check your connection before you try again.";
  const handOverPath = `/api/showroom/visits/${jordan.id}/handover`;
  const button = (action: string, name = "Jordan Sample") => screen.getByRole("button", { name: `${action}: ${name}` });
  const offered = (name = "Jordan Sample") =>
    within(rowOf(here(), name))
      .getAllByRole("button")
      .map((b) => b.textContent);
  /** The dialog that asks first, and its buttons. */
  const dialog = () => screen.getByRole("dialog");
  const asked = () => within(dialog());
  const confirmOf = (action: string) => asked().getByRole("button", { name: action === next ? "Hand over" : "Take this customer" });
  const ask = (action: string, name?: string) => userEvent.setup().click(button(action, name));
  /** Asks, and confirms in the dialog. */
  const press = async (action: string, name?: string) => {
    await ask(action, name);
    await userEvent.setup().click(confirmOf(action));
  };
  const close = () => userEvent.setup().click(asked().getByRole("button", { name: "Close" }));
  const closed = () =>
    waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
  const toast = (text: string) => screen.findAllByText(text);
  const handovers = (app: CrmAreaResult) => writes(app).map((r) => r.body);

  type Options = NonNullable<Parameters<typeof openFloor>[1]>;
  async function open(visits: BoardVisit[] = [jordan, taylor], { showroom, ...options }: Options = {}) {
    const app = openFloor(visits, { ...options, showroom: { queues: { [storeId]: queueOf([p.riley, "WithCustomer"], p.avery, p.me) }, ...showroom } });
    await floorShown();
    return app;
  }
  const fail = (app: CrmAreaResult, ...failing: ShowroomState["failing"]) => {
    app.crm.state.showroom.failing = failing;
  };

  it("A_salesperson_may_take_a_colleague_s_customer_and_not_hand_on", async () => {
    await open([jordan, own]);
    expect(offered()).toEqual(["End visit", mine]);
    // One's own visit is only ended.
    expect(offered("Sam Placeholder")).toEqual(["End visit"]);
    await noAxeViolations();
  });

  it("A_manager_may_do_both_but_not_with_their_own", async () => {
    await open([jordan, own], { stores: [manager] });
    expect(offered()).toEqual(["End visit", next, mine]);
    expect(offered("Sam Placeholder")).toEqual(["End visit"]);
    await noAxeViolations();
  });

  it("A_visit_with_no_salesperson_can_be_handed_on_and_taken", async () => {
    const app = await open([visitOf(1, { salespersonId: null, salespersonName: null })], { stores: [manager] });
    expect(offered()).toEqual(["End visit", next, mine]);
    await press(next);
    expect(await toast("Jordan Sample's visit is now with Avery Fictional.")).not.toHaveLength(0);
    expect(handovers(app)).toEqual([{ to: "next", expectedSalespersonId: null }]);
  });

  it.each<[string, string[], string[]]>([
    ["only_reads", ["lead.read", "customer.read"], []],
    ["assigns_but_may_not_write", ["lead.read", "lead.assign"], []],
  ])("Nothing_is_offered_to_someone_who_%s", async (_who, permissions, buttons) => {
    await open([jordan], { stores: [crmStore({ ...exampleStore, permissions })] });
    expect(within(rowOf(here(), "Jordan Sample")).queryAllByRole("button")).toEqual(buttons);
  });

  it("Someone_the_queue_says_cannot_take_customers_is_not_offered_them", async () => {
    await open([jordan], { stores: [manager], showroom: { people: { [p.me]: { displayName: "Dana Example", canTakeCustomers: false }, [p.riley]: { displayName: "Riley Example", canTakeCustomers: true } } } });
    expect(offered()).toEqual(["End visit", next]);
  });

  it("A_visit_from_an_earlier_day_can_only_be_ended", async () => {
    await open([overnight, jordan], { stores: [manager] });
    expect(offered("Drew Sample")).toEqual(["End visit"]);
    expect(offered()).toEqual(["End visit", next, mine]);
  });

  it("At_a_store_with_no_time_zone_nobody_knows_the_day_and_both_stay", async () => {
    await open([overnight], { stores: [crmStore({ ...noZoneStore, permissions: managerCodes })] });
    expect(offered("Drew Sample")).toEqual(["End visit", next, mine]);
  });

  it("Handed_to_the_next_person_up_it_is_said_and_everything_is_read_again", async () => {
    const app = await open(undefined, { stores: [manager] });
    const before = [paths.open, paths.board, paths.queue].map((path) => gets(app, path).length);
    await press(next);
    expect(await toast("Jordan Sample's visit is now with Avery Fictional.")).not.toHaveLength(0);
    await appSettled();
    expect(handovers(app)).toEqual([{ to: "next", expectedSalespersonId: p.riley }]);
    expect(rowOf(here(), "Jordan Sample")).toHaveTextContent("With Avery Fictional");
    expect([paths.open, paths.board, paths.queue].map((path) => gets(app, path).length)).toEqual(before.map((n) => n + 1));
    await closed();
    // Never left on a button that hands over or takes.
    expect(hereHeading()).toHaveFocus();
    await noAxeViolations();
  });

  it("Taken_by_me_the_focus_goes_to_the_heading", async () => {
    const app = await open();
    await press(mine);
    expect(await toast("Jordan Sample's visit is now with Dana Example.")).not.toHaveLength(0);
    await appSettled();
    expect(handovers(app)).toEqual([{ to: "me", expectedSalespersonId: p.riley }]);
    expect(offered()).toEqual(["End visit"]);
    expect(hereHeading()).toHaveFocus();
  });

  it("A_customer_with_no_name_is_a_customer", async () => {
    await open([visitOf(1, { customerName: null })]);
    await press(mine, "Customer with no name");
    expect(await toast("A customer's visit is now with Dana Example.")).not.toHaveLength(0);
  });

  it("Two_presses_send_one_and_the_dialog_stays_until_the_list_was_read_again", async () => {
    const app = await open(undefined, { stores: [manager] });
    const [write, read] = [app.crm.hold("POST", handOverPath), app.crm.hold("GET", paths.open)];
    await ask(next);
    const confirm = confirmOf(next);
    act(() => {
      confirm.click();
      confirm.click();
    });
    await write.arrived;
    for (const name of ["Hand over", "Cancel", "Close"]) expect(asked().getByRole("button", { name })).toHaveAttribute("aria-disabled", "true");
    write.release();
    await read.arrived;
    await userEvent.setup().keyboard("{Escape}");
    act(() => {
      confirm.click();
    });
    expect(dialog()).toBeInTheDocument();
    read.release();
    await closed();
    await appSettled();
    expect(handovers(app)).toHaveLength(1);
  });

  // Final review B, I1: the list's buttons only ask.
  it("Enter_three_times_on_a_row_hands_nothing_over", async () => {
    const user = userEvent.setup();
    const app = await open(undefined, { stores: [manager] });
    for (const action of [next, mine]) {
      act(() => {
        button(action).focus();
      });
      await user.keyboard("{Enter}{Enter}{Enter}");
      expect(dialog()).toHaveFocus();
      expect(confirmOf(action)).not.toHaveFocus();
      await appSettled();
      expect(writes(app)).toEqual([]);
      await user.keyboard("{Escape}");
      await closed();
      expect(hereHeading()).toHaveFocus();
    }
  });

  // Review of the final fixes, m1: the confirming button can lie where the row's button was.
  it.each([next, mine])("The_second_click_of_a_double_click_does_not_confirm_%s", async (action) => {
    const app = await open(undefined, { stores: [manager] });
    await ask(action);
    fireEvent.click(confirmOf(action), { detail: 2 });
    fireEvent.click(confirmOf(action), { detail: 3 });
    await appSettled();
    expect(writes(app)).toEqual([]);
    expect(dialog()).toHaveAccessibleName(action);
    expect(confirmOf(action)).not.toHaveAttribute("aria-disabled");
    // A click of its own confirms, at once.
    fireEvent.click(confirmOf(action), { detail: 1 });
    await closed();
    expect(handovers(app)).toHaveLength(1);
  });

  it.each([next, mine])("Enter_on_the_confirming_button_confirms_%s", async (action) => {
    const app = await open(undefined, { stores: [manager] });
    await ask(action);
    act(() => {
      confirmOf(action).focus();
    });
    await userEvent.setup().keyboard("{Enter}");
    await closed();
    expect(handovers(app)).toHaveLength(1);
  });

  // The same review, m5. Behind the dialog no person can press; a script can.
  it("A_press_on_another_row_opens_a_dialog_of_its_own_and_carries_nothing_over", async () => {
    const app = await open(undefined, { stores: [manager] });
    const others = button(next, "Taylor Mock");
    fail(app, failure("POST", "/handover", 503, "service-unavailable"));
    await press(next);
    expect(await asked().findByText("The visit was not handed over.")).toBeInTheDocument();
    const first = dialog();
    act(() => {
      others.click();
    });
    await waitFor(() => {
      expect(dialog()).toHaveAccessibleDescription("Taylor Mock, with Morgan Example.");
    });
    expect(first).not.toBeInTheDocument();
    expect(asked().queryByText("The visit was not handed over.")).not.toBeInTheDocument();
    await waitFor(() => {
      expect(dialog()).toHaveFocus();
    });
    expect(await axe(document.body)).toHaveNoViolations();
    await userEvent.setup().click(confirmOf(next));
    await closed();
    expect(writes(app).map((r) => r.path)).toEqual([handOverPath, `/api/showroom/visits/${taylor.id}/handover`]);
  });

  it("A_save_under_way_neither_closes_nor_changes_the_dialog_of_another_row", async () => {
    const app = await open(undefined, { stores: [manager] });
    const others = button(next, "Taylor Mock");
    const held = app.crm.hold("POST", handOverPath);
    await press(next);
    await held.arrived;
    act(() => {
      others.click();
    });
    expect(await asked().findByText("Another change at this store is still being saved.")).toBeInTheDocument();
    held.release();
    expect(await toast("Example Motors: Jordan Sample's visit is now with Avery Fictional.")).not.toHaveLength(0);
    expect(dialog()).toHaveAccessibleDescription("Taylor Mock, with Morgan Example.");
    expect(handovers(app)).toHaveLength(1);
  });

  it("After_a_handover_more_presses_of_Enter_hand_nothing_on", async () => {
    const user = userEvent.setup();
    const app = await open(undefined, { stores: [manager] });
    await ask(next);
    act(() => {
      confirmOf(next).focus();
    });
    await user.keyboard("{Enter}");
    await closed();
    await user.keyboard("{Enter}{Enter}");
    await appSettled();
    expect(handovers(app)).toHaveLength(1);
    expect(rowOf(here(), "Jordan Sample")).toHaveTextContent("With Avery Fictional");
  });

  it("It_asks_with_the_customer_their_salesperson_and_who_is_next_up", async () => {
    const app = await open(undefined, { stores: [manager] });
    await ask(next);
    expect(dialog()).toHaveAccessibleName(next);
    expect(dialog()).toHaveAccessibleDescription("Jordan Sample, with Riley Example.");
    expect(confirmOf(next)).toHaveAccessibleDescription("Next up: Avery Fictional");
    expect(await axe(document.body)).toHaveNoViolations();
    // As the queue shows it now.
    app.crm.state.showroom.queues[storeId] = queueOf([p.riley, "WithCustomer"], [p.avery, "Away"], p.morgan);
    await returnToWindow();
    expect(asked().getByText("Next up: Morgan Example")).toBeInTheDocument();
    await userEvent.setup().click(asked().getByRole("button", { name: "Cancel" }));
    await closed();
    expect(hereHeading()).toHaveFocus();
    expect(writes(app)).toEqual([]);
  });

  it("Taking_asks_too_and_takes_nobody_s_turn", async () => {
    await open([visitOf(1, { salespersonId: null, salespersonName: null })]);
    await ask(mine);
    expect(dialog()).toHaveAccessibleName(mine);
    expect(dialog()).toHaveAccessibleDescription("Jordan Sample, with no salesperson.");
    expect(asked().queryByText(/^Next up/)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it.each<[string, Partial<ShowroomState>, string]>([
    ["nobody_is_available", { queues: { [storeId]: queueOf([p.riley, "WithCustomer"], [p.avery, "Away"]) } }, "Nobody else is available to take the customer."],
    ["the_queue_cannot_be_read", { failing: [failure("GET", "/up-queue", 503, "service-unavailable", { times: 9 })] }, "Who is next up cannot be read right now."],
  ])("When_%s_it_says_so_and_the_server_decides", async (_what, showroom, line) => {
    const app = await open(undefined, { stores: [manager], showroom });
    await ask(next);
    expect(confirmOf(next)).toHaveAccessibleDescription(line);
    await userEvent.setup().click(confirmOf(next));
    await waitFor(() => {
      expect(handovers(app)).toEqual([{ to: "next", expectedSalespersonId: p.riley }]);
    });
  });

  it("Rows_that_move_do_not_change_which_visit_the_open_dialog_is_about", async () => {
    const app = await open(undefined, { stores: [manager] });
    await ask(next, "Taylor Mock");
    app.crm.state.showroom.visits[storeId] = [visitOf(5, { customerName: "Alex Sample", arrivedAt: "2026-12-18T14:00:00Z" }), taylor];
    await returnToWindow();
    expect(dialog()).toHaveAccessibleDescription("Taylor Mock, with Morgan Example.");
    await userEvent.setup().click(confirmOf(next));
    expect(await toast("Taylor Mock's visit is now with Avery Fictional.")).not.toHaveLength(0);
    expect(writes(app).map((r) => [r.path, r.body])).toEqual([[`/api/showroom/visits/${taylor.id}/handover`, { to: "next", expectedSalespersonId: p.morgan }]]);
  });

  it.each<[string, () => BoardVisit[], string, string]>([
    ["has_somebody_else", () => [{ ...jordan, salespersonId: p.morgan, salespersonName: "Morgan Example" }, taylor], "The visit changed.", "Jordan Sample, with Morgan Example."],
    ["has_ended", () => [taylor], "The visit has ended.", "Jordan Sample, with Riley Example."],
  ])("When_the_visit_%s_meanwhile_the_dialog_says_so_and_only_closes", async (_what, visits, title, who) => {
    const app = await open(undefined, { stores: [manager] });
    await ask(next);
    app.crm.state.showroom.visits[storeId] = visits();
    await returnToWindow();
    expect(asked().getByText(title)).toBeInTheDocument();
    expect(dialog()).toHaveAccessibleDescription(who);
    expect(asked().getAllByRole("button").map((b) => b.textContent)).toEqual(["Close"]);
    expect(await axe(document.body)).toHaveNoViolations();
    await close();
    await closed();
    expect(hereHeading()).toHaveFocus();
    expect(writes(app)).toEqual([]);
  });

  // Task 4 review, I1.
  it("When_the_row_goes_the_focus_is_never_on_another_customer_s_button", async () => {
    const app = await open(undefined, { stores: [manager] });
    act(() => {
      button(next).focus();
    });
    app.crm.state.showroom.visits[storeId] = [taylor];
    await returnToWindow();
    expect(hereHeading()).toHaveFocus();
  });

  it("Enter_twice_on_a_visit_that_has_ended_hands_nobody_else_s_visit_over", async () => {
    const user = userEvent.setup();
    const app = await open(undefined, { stores: [manager] });
    app.crm.state.showroom.visits[storeId] = [{ ...jordan, departedAt: "2026-12-18T15:00:00Z", outcome: "Sold" }, taylor];
    act(() => {
      button(next).focus();
    });
    await user.keyboard("{Enter}");
    act(() => {
      confirmOf(next).focus();
    });
    await user.keyboard("{Enter}");
    expect(await screen.findByText("The visit changed.")).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.queryByRole("button", { name: "Hand over" })).not.toBeInTheDocument();
    });
    expect(dialog().contains(document.activeElement)).toBe(true);
    await user.keyboard("{Enter}{Escape}");
    await closed();
    expect(visitors(here())).toEqual(["Taylor Mock"]);
    expect(hereHeading()).toHaveFocus();
    await user.keyboard("{Enter}");
    await appSettled();
    expect(writes(app).map((r) => r.path)).toEqual([handOverPath]);
    expect(rowOf(here(), "Taylor Mock")).toHaveTextContent("With Morgan Example");
  });

  // Task 4 review, I2: one save at a time at a store.
  it("During_a_handover_the_queue_cannot_be_changed", async () => {
    const app = await open(undefined, { stores: [manager] });
    const held = app.crm.hold("POST", handOverPath);
    await press(next);
    await held.arrived;
    // Behind the dialog, which holds the pointer.
    const away = screen.getByText("Step away");
    expect(away).toHaveAttribute("aria-disabled", "true");
    fireEvent.click(away);
    held.release();
    await waitFor(() => {
      expect(away).not.toHaveAttribute("aria-disabled");
    });
    expect(writes(app).map((r) => r.path)).toEqual([handOverPath]);
  });

  it("During_a_change_of_the_queue_no_visit_is_handed_over_or_ended", async () => {
    const user = userEvent.setup();
    const app = await open(undefined, { stores: [manager] });
    const held = app.crm.hold("POST", `${paths.queue}/away`);
    await user.click(screen.getByRole("button", { name: "Step away" }));
    await held.arrived;
    for (const action of [next, mine]) {
      await ask(action);
      expect(asked().getByText("Another change at this store is still being saved.")).toBeInTheDocument();
      expect(confirmOf(action)).toHaveAttribute("aria-disabled", "true");
      await user.click(confirmOf(action));
      expect(await axe(document.body)).toHaveNoViolations();
      await user.click(asked().getByRole("button", { name: "Cancel" }));
      await closed();
    }
    await user.click(endButton("Jordan Sample"));
    const dialog = within(screen.getByRole("dialog"));
    expect(dialog.getByText("Another change at this store is still being saved.")).toBeInTheDocument();
    expect(dialog.getByRole("button", { name: "End visit" })).toHaveAttribute("aria-disabled", "true");
    await user.type(dialog.getByRole("textbox", { name: /Outcome/ }), "Sold{Enter}");
    expect(writes(app).map((r) => r.path)).toEqual([`${paths.queue}/away`]);
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    await waitFor(() => {
      expect(dialog.getByRole("button", { name: "End visit" })).not.toHaveAttribute("aria-disabled");
    });
    expect(dialog.queryByText("Another change at this store is still being saved.")).not.toBeInTheDocument();
  });

  it("A_slow_End_visit_still_counts_after_a_store_switch_and_back", async () => {
    const user = userEvent.setup();
    const other = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" });
    const app = await open(undefined, { stores: [manager, other] });
    await user.click(endButton("Jordan Sample"));
    await user.click(screen.getByRole("button", { name: "Sold" }));
    const held = app.crm.hold("POST", paths.end(jordan));
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "End visit" }));
    await held.arrived;
    const chooseStore = (value: string) => {
      // Behind the dialog, which holds the pointer: the selector's own change.
      fireEvent.change(screen.getByRole("combobox", { name: "Store", hidden: true }), { target: { value } });
    };
    chooseStore(other.rooftopId);
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    chooseStore(storeId);
    const away = await screen.findByRole("button", { name: "Step away" });
    expect(away).toHaveAttribute("aria-disabled", "true");
    await user.click(away);
    await press(next, "Taylor Mock");
    expect(confirmOf(next)).toHaveAttribute("aria-disabled", "true");
    held.release();
    await waitFor(() => {
      expect(confirmOf(next)).not.toHaveAttribute("aria-disabled");
    });
    expect(writes(app).map((r) => r.path)).toEqual([paths.end(jordan)]);
  });

  // Task 4 review, m1.
  it("Whoever_joined_the_queue_since_is_named_from_the_list", async () => {
    const app = await open(undefined, { stores: [manager], showroom: { queues: { [storeId]: queueOf([p.riley, "WithCustomer"]) } } });
    app.crm.state.showroom.queues[storeId] = queueOf([p.riley, "WithCustomer"], p.avery);
    await press(next);
    expect(await toast("Jordan Sample's visit is now with Avery Fictional.")).not.toHaveLength(0);
  });

  it("When_nothing_names_them_the_sentence_names_nobody", async () => {
    const app = await open(undefined, { stores: [manager], showroom: { queues: { [storeId]: queueOf([p.riley, "WithCustomer"]) } } });
    app.crm.state.showroom.queues[storeId] = queueOf([p.riley, "WithCustomer"], p.avery);
    app.crm.state.showroom.failing = ["/open-visits", "/up-queue"].map((path) => failure("GET", path, 503, "service-unavailable", { times: 9 }));
    await press(next);
    expect(await toast("Jordan Sample's visit was handed over.")).not.toHaveLength(0);
    expect(screen.queryByText(/Name unavailable/)).not.toBeInTheDocument();
  });

  it("Somebody_was_faster_it_says_the_visit_changed_and_shows_who_has_it", async () => {
    const app = await open(undefined, { stores: [manager] });
    app.crm.state.showroom.visits[storeId] = [{ ...jordan, salespersonId: p.morgan, salespersonName: "Morgan Example" }, taylor];
    await press(next);
    expect(await asked().findByText("The visit changed.")).toBeInTheDocument();
    expect(asked().getByText(listReadAgain)).toBeInTheDocument();
    expect(dialog()).toHaveAccessibleDescription("Jordan Sample, with Morgan Example.");
    expect(asked().queryByRole("button", { name: "Hand over" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await close();
    await closed();
    expect(rowOf(here(), "Jordan Sample")).toHaveTextContent("With Morgan Example");
    // Asked again, it says whom it saw.
    await press(next);
    expect(await toast("Jordan Sample's visit is now with Avery Fictional.")).not.toHaveLength(0);
    expect(handovers(app).at(-1)).toEqual({ to: "next", expectedSalespersonId: p.morgan });
  });

  it("A_list_that_could_not_be_read_is_not_said_to_be_read", async () => {
    const app = await open(undefined, { stores: [manager] });
    fail(app, failure("POST", "/handover", 409, "conflict"), failure("GET", "/open-visits", 503, "service-unavailable"));
    await press(next);
    expect(await screen.findByText(listNotRead)).toBeInTheDocument();
    await returnToWindow();
    expect(screen.getByText(listReadAgain)).toBeInTheDocument();
    expect(screen.queryByText(listNotRead)).not.toBeInTheDocument();
  });

  it("Nobody_can_tell_whether_it_was_handed_over_and_the_dialog_shows_who_has_it", async () => {
    const app = await open(undefined, { stores: [manager] });
    fail(app, failure("POST", "/handover", 0, "", { afterCommit: true }));
    await press(next);
    expect(await asked().findByText("We could not tell whether the visit was handed over.")).toBeInTheDocument();
    expect(asked().getByText(listReadAgain)).toBeInTheDocument();
    expect(dialog()).toHaveAccessibleDescription("Jordan Sample, with Avery Fictional.");
    expect(asked().getAllByRole("button").map((b) => b.textContent)).toEqual(["Close"]);
    expect(await axe(document.body)).toHaveNoViolations();
    expect(handovers(app)).toHaveLength(1);
  });

  // Final review B, I2.
  it("A_handover_that_is_never_answered_lets_go_after_its_time_limit", async () => {
    const limits = heldLimits();
    const app = await open(undefined, { stores: [manager] });
    app.crm.hold("POST", handOverPath);
    await press(next);
    await waitFor(() => {
      expect(handovers(app)).toHaveLength(1);
    });
    expect(limits.ms).toEqual([30_000]);
    limits.pass();
    expect(await asked().findByText("We could not tell whether the visit was handed over.")).toBeInTheDocument();
    expect(asked().getByText(listReadAgain)).toBeInTheDocument();
    await close();
    await closed();
    // The store is free again.
    await userEvent.setup().click(screen.getByRole("button", { name: "Step away" }));
    expect(await screen.findByText("You are marked as away.")).toBeInTheDocument();
  });

  it.each([
    ["nobody_else", failure("POST", "/handover", 409, "no-salesperson-available"), "Nobody else is available to take the customer.", true],
    ["cannot_take", failure("POST", "/handover", 400, "validation-failed", { errors: { to: "You cannot take customers at this store." } }), "You cannot take customers at this store.", false],
    ["busy", failure("POST", "/handover", 503, "service-unavailable"), "DealerDynamo is busy. Try again in a minute.", true],
  ])("Refused_%s_it_says_why", async (_what, failing, line, again) => {
    const app = await open(undefined, { stores: [manager] });
    fail(app, failing);
    await press(next);
    expect(await asked().findByText("The visit was not handed over.")).toBeInTheDocument();
    expect(asked().getByText(line)).toBeInTheDocument();
    expect(asked().queryByRole("button", { name: "Hand over" }) !== null).toBe(again);
    expect(dialog().contains(document.activeElement)).toBe(true);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_lost_right_is_said_and_the_buttons_go", async () => {
    const app = await open([jordan], { stores: [manager] });
    app.setStores([crmStore({ ...exampleStore, permissions: ["lead.read", "customer.read"] })]);
    await press(next);
    expect(await asked().findByText("You no longer have access to this.")).toBeInTheDocument();
    expect(asked().getAllByRole("button").map((b) => b.textContent)).toEqual(["Close"]);
    await close();
    await closed();
    expect(within(rowOf(here(), "Jordan Sample")).queryAllByRole("button")).toEqual([]);
    expect(hereHeading()).toHaveFocus();
  });

  it.each([
    ["saved", [], "Example Motors: A customer's visit was handed over."],
    ["unclear", [failure("POST", "/handover", 500, "server-error")], "Example Motors: We could not tell whether the visit was handed over."],
    ["refused", [failure("POST", "/handover", 409, "no-salesperson-available")], "Example Motors: The visit was not handed over. Nobody else is available to take the customer."],
  ])("When_the_page_has_gone_a_toast_says_it_was_%s", async (_what, failing, text) => {
    const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
    const app = await open(undefined, { stores: [manager], extra: <ReadMeAgain /> });
    fail(app, ...failing);
    const held = app.crm.hold("POST", handOverPath);
    await press(next);
    await held.arrived;
    app.account.state.stores = [bay];
    act(() => {
      screen.getByText("Test: read who I am again").click();
    });
    await waitFor(() => {
      expect(screen.queryByText("Jordan Sample")).not.toBeInTheDocument();
    });
    app.crm.state.stores = [manager, bay];
    held.release();
    expect(await toast(text)).not.toHaveLength(0);
  });
});
