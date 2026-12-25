import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { ReadMeAgain } from "../../../test/ReadMeAgain";
import type { CrmAreaResult } from "../../../test/crmArea";
import { comeBack, failure, floorShown, gets, heldLimits, here, meReads, movingClock, noAxeViolations, openFloor, paths, returnToWindow, rowOf, storeId, writes } from "../../../test/crmShowroomPage";
import { crmStore, exampleStore, managerCodes } from "../../../test/fixtures/crm";
import { customer360 } from "../../../test/fixtures/crmCustomers";
import { queueOf, showroomPeople as p, visitOf, type BoardVisit, type QueueMember, type ShowroomState } from "../../../test/fixtures/crmShowroom";
import { appSettled } from "../../../test/settled";
import { crmKeys } from "../crmKeys";

/**
 * What the walk-in dialog offers when the customer is in the showroom today (CRM return visits design 5.1), through the Showroom page.
 * Riley Example has had Jordan Sample since 9:50 AM; it is 10:00 AM Eastern on 18 Dec 2026. I am Dana Example. All people are made up.
 */
const jordan = customer360(1);
const visit = visitOf(1, { customerId: jordan.id, customerName: "Jordan Sample", arrivedAt: "2026-12-18T14:50:00Z" });
const callPath = `/api/showroom/visits/${visit.id}/call`;
const handOverPath = `/api/showroom/visits/${visit.id}/handover`;
const manager = crmStore({ ...exampleStore, permissions: managerCodes });
const people = [
  { userId: p.me, displayName: "Dana Example" },
  { userId: p.morgan, displayName: "Morgan Example" },
  { userId: p.riley, displayName: "Riley Example" },
  { userId: p.avery, displayName: "Avery Fictional" },
];

const withRiley = "Riley Example has been with this customer since 9:50 AM.";
const tell = "Tell Riley Example the customer is waiting";
const told = (time = "10:00 AM") => `Riley Example was told at ${time}.`;
const tellFirst = "Tell Riley Example first. Two minutes later you can hand the customer to the next person up.";
const opens = (time = "10:02 AM") => `You can hand the customer to the next person up at ${time}.`;
const next = "Hand to the next person up";
const mine = "Take this customer myself";
const listReadAgain = "The list was read again. Check who has the customer before you try again.";
const listNotRead = "We could not read the list again. Check your connection before you try again.";

const user = () => userEvent.setup();
const dialog = () => screen.getByRole("dialog", { name: "Log a walk-in" });
const inside = () => within(dialog());
const button = (name: string) => inside().getByRole("button", { name });
const press = (name: string) => user().click(button(name));
/** The handover has its place from the start, and waits: its words say what for. */
const handOverWaits = (why: string) => {
  expect(button(next)).toHaveAttribute("aria-disabled", "true");
  expect(button(next)).toHaveAccessibleDescription(why);
};
const handOverOpen = (description = "Next up: Morgan Example") => {
  expect(button(next)).not.toHaveAttribute("aria-disabled");
  expect(button(next)).toHaveAccessibleDescription(description);
};
/** The dialog's buttons but its own Close and Cancel. */
const offered = () =>
  inside()
    .getAllByRole("button")
    .map((b) => b.textContent)
    .filter((name) => !["Close", "Cancel", "Choose another customer", "Search"].includes(name));
const sent = (app: CrmAreaResult, path: string) => writes(app).filter((r) => r.path === path);
const toast = (text: string) => screen.findAllByText(text);
const closed = () =>
  waitFor(() => {
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

type Options = Omit<NonNullable<Parameters<typeof openFloor>[1]>, "showroom"> & { over?: Partial<BoardVisit>; queue?: QueueMember[]; showroom?: Partial<ShowroomState> };

/** Opens the dialog and chooses Jordan Sample, who is here. */
async function openStop({ over = {}, queue = queueOf([p.riley, "WithCustomer"], p.morgan, p.me), showroom, ...options }: Options = {}) {
  const app = openFloor([{ ...visit, ...over }], { ...options, crm: { customers: [jordan], work: { people: { [storeId]: people } } }, showroom: { queues: { [storeId]: queue }, ...showroom } });
  await floorShown();
  await chooseJordan();
  return app;
}
async function chooseJordan() {
  const u = user();
  await u.click(screen.getByRole("button", { name: "Log a walk-in" }));
  await u.type(inside().getByRole("searchbox"), "Sample");
  await u.click(button("Search"));
  await u.click(await inside().findByRole("button", { name: /^Jordan Sample/ }));
  await appSettled();
}
/** On a clock the test moves; the fake server's moves with it. */
async function openTimed(options: Options = {}) {
  const clock = movingClock("2026-12-18T15:00:00Z");
  const app = await openStop({ now: clock.now, ...options });
  const pass = async (ms: number) => {
    app.crm.state.showroom.clock = new Date(clock.now().getTime() + ms).toISOString();
    await clock.pass(ms);
  };
  return { app, pass };
}
const failNext = (app: CrmAreaResult, ...failing: ShowroomState["failing"]) => {
  app.crm.state.showroom.failing = failing;
};

afterEach(() => {
  vi.useRealTimers();
});

describe("The customer is here: who may do what", () => {
  it("A_salesperson_may_tell_and_take_and_must_tell_before_handing_over", async () => {
    const app = await openStop();
    expect(inside().getByText(withRiley)).toBeInTheDocument();
    expect(offered()).toEqual([tell, next, mine, "Show the visit"]);
    handOverWaits(tellFirst);
    await press(next);
    await noAxeViolations();
    expect(writes(app)).toEqual([]);
  });

  it("A_manager_may_hand_over_at_once_and_sees_whose_turn_it_takes", async () => {
    await openStop({ stores: [manager] });
    expect(offered()).toEqual([tell, next, mine, "Show the visit"]);
    expect(inside().getByText("Next up: Morgan Example")).toBeInTheDocument();
    expect(button(next)).toHaveAccessibleDescription("Next up: Morgan Example");
    await noAxeViolations();
  });

  it.each<[string, Options]>([
    ["is_away", { queue: queueOf([p.riley, "Away"], p.morgan) }],
    ["is_not_in_the_queue", { queue: queueOf(p.morgan) }],
    ["cannot_take_customers", { showroom: { people: { [p.riley]: { displayName: "Riley Example", canTakeCustomers: false } } } }],
  ])("Handing_over_is_offered_at_once_when_the_salesperson_%s", async (_why, options) => {
    await openStop(options);
    expect(offered()).toEqual([tell, next, mine, "Show the visit"]);
    handOverOpen();
  });

  it("With_no_salesperson_there_is_nobody_to_tell", async () => {
    await openStop({ over: { salespersonId: null, salespersonName: null } });
    expect(inside().getByText("This customer has an open visit since 9:50 AM.")).toBeInTheDocument();
    expect(offered()).toEqual([next, mine, "Show the visit"]);
    await noAxeViolations();
  });

  it("While_the_queue_cannot_be_read_they_are_told_first", async () => {
    await openStop({ showroom: { failing: [failure("GET", "/up-queue", 503, "service-unavailable", { times: 9 })] } });
    expect(offered()).toEqual([tell, next, mine, "Show the visit"]);
    handOverWaits(tellFirst);
  });

  it("A_manager_is_told_when_who_is_next_up_cannot_be_read", async () => {
    await openStop({ stores: [manager], showroom: { failing: [failure("GET", "/up-queue", 503, "service-unavailable", { times: 9 })] } });
    handOverOpen("Who is next up cannot be read right now.");
  });

  it("My_own_visit_can_only_be_shown", async () => {
    await openStop({ stores: [manager], over: { salespersonId: p.me, salespersonName: "Dana Example" } });
    expect(inside().getByText("You have been with this customer since 9:50 AM.")).toBeInTheDocument();
    expect(offered()).toEqual(["Show the visit"]);
    await noAxeViolations();
  });

  it("Someone_the_queue_says_cannot_take_customers_is_not_offered_them", async () => {
    await openStop({ showroom: { people: { [p.me]: { displayName: "Dana Example", canTakeCustomers: false } } } });
    expect(offered()).toEqual([tell, next, "Show the visit"]);
  });

  it("A_name_that_cannot_be_read_is_not_put_in_the_sentences", async () => {
    await openStop({ over: { salespersonName: null, salespersonId: "00000000-0000-4000-8000-00000000dead" } });
    expect(inside().getByText("Their salesperson has been with this customer since 9:50 AM.")).toBeInTheDocument();
    expect(offered()[0]).toBe("Tell their salesperson the customer is waiting");
  });
});

describe("The customer is here: telling the salesperson", () => {
  it("Told_then_two_minutes_later_the_handover_is_offered", async () => {
    const { app, pass } = await openTimed();
    await press(tell);
    expect(await inside().findByText(told())).toBeInTheDocument();
    expect(inside().getByText(opens())).toBeInTheDocument();
    expect(button(tell)).toHaveFocus();
    // Final review B, I1: no button moves under the pointer when it opens.
    const buttons = inside().getAllByRole("button");
    const lines = inside().getByText(opens()).parentElement?.children.length;
    handOverWaits(opens());
    await noAxeViolations();
    await pass(119_000);
    handOverWaits(opens());
    await press(next);
    // At its moment, not at the page's next tick, and the focus does not move.
    act(() => {
      button(tell).focus();
    });
    await pass(1000);
    handOverOpen();
    expect(inside().getAllByRole("button")).toEqual(buttons);
    expect(inside().getByText("Next up: Morgan Example").parentElement?.children).toHaveLength(lines ?? 0);
    expect(inside().getByText("Next up: Morgan Example").closest("[role=status]")).not.toBeNull();
    expect(inside().queryByText(opens())).not.toBeInTheDocument();
    expect(button(tell)).toHaveFocus();
    await noAxeViolations();
    expect(sent(app, callPath)).toHaveLength(1);
  });

  it("Pressed_again_within_a_minute_says_the_same_and_sends_once", async () => {
    const { app, pass } = await openTimed();
    await press(tell);
    await inside().findByText(told());
    await pass(59_000);
    await press(tell);
    expect(inside().getByText(told())).toBeInTheDocument();
    expect(sent(app, callPath)).toHaveLength(1);
    // Later it is sent again, and the two minutes still count from the first time.
    await pass(1000);
    await press(tell);
    expect(await inside().findByText(told("10:01 AM"))).toBeInTheDocument();
    expect(inside().getByText(opens())).toBeInTheDocument();
    expect(sent(app, callPath)).toHaveLength(2);
    handOverWaits(opens());
    await pass(60_000);
    handOverOpen();
  });

  it("Closing_the_dialog_does_not_start_the_two_minutes_again", async () => {
    const { pass } = await openTimed();
    await press(tell);
    await inside().findByText(told());
    await press("Cancel");
    await closed();
    await pass(6 * 60_000);
    await chooseJordan();
    expect(inside().getByText(told())).toBeInTheDocument();
    handOverOpen();
  });

  it("Told_by_somebody_else_a_moment_ago_no_time_is_claimed", async () => {
    const { app, pass } = await openTimed();
    app.crm.state.showroom.calls = [{ visitId: visit.id, salespersonId: p.riley, at: "2026-12-18T14:59:30Z" }];
    await press(tell);
    expect(await inside().findByText("Riley Example was already told in the last minute.")).toBeInTheDocument();
    expect(inside().getByText(opens())).toBeInTheDocument();
    await pass(120_000);
    handOverOpen();
    // The minute has passed, and it is no longer said to be the last one.
    expect(inside().getByText("Riley Example was told just before 10:00 AM.")).toBeInTheDocument();
    expect(inside().queryByText(/in the last minute/)).not.toBeInTheDocument();
  });

  // The server calls whoever has the visit, and its answer does not say who that is.
  it.each([
    ["was_told", []],
    ["had_been_told_a_moment_ago", [{ visitId: visit.id, salespersonId: p.avery, at: "2026-12-18T14:59:30Z" }]],
  ])("Somebody_else_has_the_visit_by_now_and_%s_so_nothing_is_said_of_the_first", async (_what, calls) => {
    const app = await openStop();
    app.crm.state.showroom.visits[storeId] = [{ ...visit, salespersonId: p.avery, salespersonName: "Avery Fictional" }];
    app.crm.state.showroom.calls = calls;
    await press(tell);
    expect(await inside().findByText("Avery Fictional has been with this customer since 9:50 AM.")).toBeInTheDocument();
    expect(button("Tell Avery Fictional the customer is waiting")).toBeInTheDocument();
    expect(inside().queryByText(/told/)).not.toBeInTheDocument();
  });

  it("A_visit_that_had_ended_frees_the_walk_in", async () => {
    const app = await openStop();
    app.crm.state.showroom.visits[storeId] = [{ ...visit, departedAt: "2026-12-18T15:00:00Z", outcome: "Sold" }];
    await press(tell);
    expect(await inside().findByText("The visit has ended. You can log the walk-in now.")).toBeInTheDocument();
    expect(button("Log walk-in")).toBeInTheDocument();
    expect(dialog().contains(document.activeElement)).toBe(true);
  });

  it.each([
    ["read", [], listReadAgain],
    ["not_read", [failure("GET", "/open-visits", 503, "service-unavailable")], listNotRead],
  ])("Nobody_can_tell_whether_they_were_told_and_the_list_was_%s", async (_what, more, line) => {
    const app = await openStop();
    failNext(app, failure("POST", "/call", 500, "server-error"), ...more);
    await press(tell);
    expect(await inside().findByText("We could not tell whether Riley Example was told.")).toBeInTheDocument();
    expect(inside().getByText(line)).toBeInTheDocument();
    expect(inside().queryByText(opens())).not.toBeInTheDocument();
    await noAxeViolations();
    await press(tell);
    expect(await inside().findByText(told())).toBeInTheDocument();
    expect(inside().queryByText(/We could not/)).not.toBeInTheDocument();
  });

  // Final review B, I2.
  it("A_call_that_is_never_answered_lets_go_after_its_time_limit", async () => {
    const limits = heldLimits();
    const app = await openStop();
    app.crm.hold("POST", callPath);
    await press(tell);
    await waitFor(() => {
      expect(sent(app, callPath)).toHaveLength(1);
    });
    limits.pass();
    expect(await inside().findByText("We could not tell whether Riley Example was told.")).toBeInTheDocument();
    expect(inside().getByText(listReadAgain)).toBeInTheDocument();
    await press(mine);
    await closed();
    expect(await toast("Jordan Sample's visit is now with Dana Example.")).not.toHaveLength(0);
  });

  it("A_plain_refusal_says_they_were_not_told", async () => {
    const app = await openStop();
    failNext(app, failure("POST", "/call", 503, "service-unavailable"));
    await press(tell);
    expect(await inside().findByText("Riley Example was not told.")).toBeInTheDocument();
    expect(inside().getByText("DealerDynamo is busy. Try again in a minute.")).toBeInTheDocument();
  });
});

describe("The customer is here: handing over", () => {
  it("To_the_next_person_up_it_is_said_and_the_focus_is_on_the_row", async () => {
    const app = await openStop({ stores: [manager] });
    const stale = [crmKeys.timeline(jordan.id), crmKeys.opportunity("o"), crmKeys.customer(jordan.id)];
    for (const key of stale) app.queryClient.setQueryData(key, {});
    const [boards, queues] = [gets(app, paths.board).length, gets(app, paths.queue).length];
    await press(next);
    await closed();
    expect(await toast("Jordan Sample's visit is now with Morgan Example.")).not.toHaveLength(0);
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "End visit: Jordan Sample" })).toHaveFocus();
    });
    await appSettled();
    expect(sent(app, handOverPath).map((r) => r.body)).toEqual([{ to: "next", expectedSalespersonId: p.riley }]);
    expect(rowOf(here(), "Jordan Sample")).toHaveTextContent("With Morgan Example");
    expect([gets(app, paths.board).length, gets(app, paths.queue).length]).toEqual([boards + 1, queues + 1]);
    expect(stale.map((key) => app.queryClient.getQueryState(key)?.isInvalidated)).toEqual([true, true, true]);
    await noAxeViolations();
  });

  it("To_myself_takes_nobody_s_turn", async () => {
    const app = await openStop({ over: { salespersonId: null, salespersonName: null } });
    await press(mine);
    await closed();
    expect(await toast("Jordan Sample's visit is now with Dana Example.")).not.toHaveLength(0);
    expect(sent(app, handOverPath).map((r) => r.body)).toEqual([{ to: "me", expectedSalespersonId: null }]);
    expect(app.crm.state.showroom.queues[storeId]?.map((m) => m.userId)).toEqual([p.riley, p.morgan, p.me]);
  });

  // Final review B, m3: whoever gets the customer back has not been told by anybody.
  it("After_my_own_handover_the_wait_starts_again_for_whoever_was_told_before", async () => {
    const { app, pass } = await openTimed();
    await press(tell);
    await inside().findByText(told());
    await pass(120_000);
    await press(mine);
    await closed();
    app.crm.state.showroom.visits[storeId] = [visit];
    await returnToWindow();
    await chooseJordan();
    expect(inside().getByText(withRiley)).toBeInTheDocument();
    expect(inside().queryByText(told())).not.toBeInTheDocument();
    handOverWaits(tellFirst);
  });

  it("Nobody_else_available_is_said_and_the_queue_read_again", async () => {
    const app = await openStop({ stores: [manager] });
    app.crm.state.showroom.queues[storeId] = queueOf([p.riley, "WithCustomer"], [p.morgan, "Away"]);
    const queues = gets(app, paths.queue).length;
    await press(next);
    expect(await inside().findByText("The visit was not handed over.")).toBeInTheDocument();
    expect(inside().getAllByText("Nobody else is available to take the customer.")).not.toHaveLength(0);
    expect(gets(app, paths.queue)).toHaveLength(queues + 1);
    expect(button(next)).toHaveFocus();
    await noAxeViolations();
  });

  it("Somebody_was_faster_the_stop_is_drawn_again", async () => {
    const app = await openStop({ stores: [manager] });
    app.crm.state.showroom.visits[storeId] = [{ ...visit, salespersonId: p.avery, salespersonName: "Avery Fictional" }];
    await press(next);
    expect(await inside().findByText("The visit changed.")).toBeInTheDocument();
    expect(inside().getByText(listReadAgain)).toBeInTheDocument();
    expect(inside().getByText("Avery Fictional has been with this customer since 9:50 AM.")).toBeInTheDocument();
    expect(app.crm.state.showroom.visits[storeId]).toMatchObject([{ salespersonId: p.avery }]);
    await noAxeViolations();
    // Pressed again, it names whom it saw.
    await press(next);
    await closed();
    expect(sent(app, handOverPath).map((r) => (r.body as { expectedSalespersonId: string }).expectedSalespersonId)).toEqual([p.riley, p.avery]);
  });

  it("A_change_nobody_could_read_again_is_not_said_to_be_read", async () => {
    const app = await openStop({ stores: [manager] });
    app.crm.state.showroom.visits[storeId] = [{ ...visit, salespersonId: p.avery, salespersonName: "Avery Fictional" }];
    failNext(app, failure("GET", "/open-visits", 503, "service-unavailable"));
    await press(next);
    expect(await inside().findByText("The visit changed.")).toBeInTheDocument();
    expect(inside().getByText(listNotRead)).toBeInTheDocument();
    await returnToWindow();
    expect(inside().queryByText(listNotRead)).not.toBeInTheDocument();
    expect(inside().getByText(listReadAgain)).toBeInTheDocument();
  });

  it("Nobody_can_tell_whether_it_was_handed_over", async () => {
    const app = await openStop();
    failNext(app, failure("POST", "/handover", 0, "", { afterCommit: true }));
    await press(mine);
    expect(await inside().findByText("We could not tell whether the visit was handed over.")).toBeInTheDocument();
    expect(inside().getByText(listReadAgain)).toBeInTheDocument();
    // It was: the list says so.
    expect(inside().getByText("You have been with this customer since 9:50 AM.")).toBeInTheDocument();
    expect(offered()).toEqual(["Show the visit"]);
    expect(dialog().contains(document.activeElement)).toBe(true);
    await noAxeViolations();
    expect(sent(app, handOverPath)).toHaveLength(1);
  });

  it("Someone_who_may_not_take_customers_any_more_is_told", async () => {
    const app = await openStop();
    const me = app.crm.state.showroom.people[p.me];
    if (me !== undefined) me.canTakeCustomers = false;
    const before = meReads(app);
    await press(mine);
    expect(await inside().findByText("You cannot take customers at this store.")).toBeInTheDocument();
    await waitFor(() => {
      expect(meReads(app)).toBe(before + 1);
    });
    expect(offered()).not.toContain(mine);
    expect(dialog().contains(document.activeElement)).toBe(true);
  });

  it("A_lost_right_is_said_and_reads_who_I_am", async () => {
    const app = await openStop({ extra: <ReadMeAgain /> });
    app.setStores([crmStore({ ...exampleStore, permissions: ["lead.read", "customer.read"] })]);
    await press(mine);
    expect(await inside().findByText("You no longer have access to this.")).toBeInTheDocument();
    await waitFor(() => {
      expect(inside().getAllByRole("button").map((b) => b.textContent)).toEqual(["Close"]);
    });
  });

  it("Two_presses_send_one_and_nothing_else_can_be_pressed_meanwhile", async () => {
    const app = await openStop({ stores: [manager] });
    const held = app.crm.hold("POST", handOverPath);
    act(() => {
      button(next).click();
      button(next).click();
      button(mine).click();
    });
    await held.arrived;
    for (const name of [tell, next, mine, "Show the visit", "Cancel", "Close"]) expect(button(name)).toHaveAttribute("aria-disabled", "true");
    await user().keyboard("{Escape}");
    await press("Choose another customer");
    expect(inside().getByText(withRiley)).toBeInTheDocument();
    held.release();
    await closed();
    expect(writes(app)).toHaveLength(1);
  });

  it("No_walk_in_is_sent_while_a_handover_is_under_way", async () => {
    const app = await openStop({ stores: [manager] });
    const held = app.crm.hold("POST", handOverPath);
    await press(next);
    await held.arrived;
    // The visit has ended meanwhile, so nothing stops the walk-in any more.
    app.crm.state.showroom.visits[storeId] = [{ ...visit, departedAt: "2026-12-18T15:00:00Z", outcome: "Sold" }];
    comeBack();
    expect(await inside().findByRole("button", { name: "Log walk-in" })).toHaveAttribute("aria-disabled", "true");
    await press("Log walk-in");
    held.release();
    await appSettled();
    expect(sent(app, "/api/showroom/visits")).toEqual([]);
    expect(button("Log walk-in")).not.toHaveAttribute("aria-disabled");
  });

  it("Opened_again_during_a_slow_handover_it_says_so_and_its_buttons_wait", async () => {
    const other = crmStore({ rooftopId: "00000000-0000-4000-8000-0000000000ba", name: "Harbor Motors" });
    const app = await openStop({ stores: [manager, other] });
    const held = app.crm.hold("POST", handOverPath);
    await press(next);
    await held.arrived;
    const chooseStore = (value: string) => {
      // Behind the dialog, which holds the pointer: the selector's own change.
      fireEvent.change(screen.getByRole("combobox", { name: "Store", hidden: true }), { target: { value } });
    };
    chooseStore(other.rooftopId);
    await closed();
    chooseStore(storeId);
    const u = user();
    await u.click(screen.getByRole("button", { name: "Log a walk-in" }));
    await u.type(inside().getByRole("searchbox"), "Sample");
    await u.click(button("Search"));
    await u.click(await inside().findByRole("button", { name: /^Jordan Sample/ }));
    const waits = "Another change at this store is still being saved.";
    expect(await inside().findByText(waits)).toBeInTheDocument();
    for (const name of [tell, next, mine]) expect(button(name)).toHaveAttribute("aria-disabled", "true");
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    expect(await toast("Example Motors: Jordan Sample's visit is now with Morgan Example.")).not.toHaveLength(0);
    await waitFor(() => {
      expect(inside().queryByText(waits)).not.toBeInTheDocument();
    });
    expect(button(next)).not.toHaveAttribute("aria-disabled");
    expect(writes(app)).toHaveLength(1);
  });

  it.each([
    ["saved", [], "Example Motors: A customer's visit was handed over."],
    ["unclear", [failure("POST", "/handover", 500, "server-error")], "Example Motors: We could not tell whether the visit was handed over."],
    ["refused", [failure("POST", "/handover", 409, "no-salesperson-available")], "Example Motors: The visit was not handed over. Nobody else is available to take the customer."],
  ])("When_the_dialog_has_gone_a_toast_says_it_was_%s", async (_what, failing, text) => {
    const bay = crmStore({ rooftopId: "00000000-0000-4000-8000-0000000000ba", name: "Bay Motors" });
    const app = await openStop({ stores: [manager], extra: <ReadMeAgain /> });
    failNext(app, ...failing);
    const held = app.crm.hold("POST", handOverPath);
    await press(next);
    await held.arrived;
    app.account.state.stores = [bay];
    act(() => {
      screen.getByText("Test: read who I am again").click();
    });
    await closed();
    app.crm.state.stores = [manager, bay];
    held.release();
    expect(await toast(text)).not.toHaveLength(0);
  });

  it("No_customer_name_reaches_the_address_or_the_console", async () => {
    const spies = (["log", "info", "warn", "error", "debug"] as const).map((level) => vi.spyOn(console, level));
    const app = await openStop({ stores: [manager] });
    await press(next);
    await closed();
    const kept = [...app.locations, window.location.href, JSON.stringify(spies.map((spy) => spy.mock.calls))];
    expect(kept.filter((text) => /Jordan|Sample/.test(text))).toEqual([]);
    for (const spy of spies) spy.mockRestore();
  });
});
