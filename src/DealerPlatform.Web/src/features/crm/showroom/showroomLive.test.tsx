import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { renderCrmArea, type CrmAreaResult } from "../../../test/crmArea";
import { failure, floorShown, gets, here, hereHeading, left, noAxeViolations, noZoneStore, openFloor, paths, storeId, visitors, writes } from "../../../test/crmShowroomPage";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { crmId, crmStore, crmStoreIds } from "../../../test/fixtures/crm";
import { customer360 } from "../../../test/fixtures/crmCustomers";
import { queueOf, showroomPeople as p, visitOf, walkIn, type BoardVisit } from "../../../test/fixtures/crmShowroom";
import { appSettled } from "../../../test/settled";

/** The Showroom page under the server's pushes (CRM showroom design 5.6): what is read again, and that no dialog is closed or emptied. */
const jordan = visitOf(1);
const taylor = visitOf(2, { arrivedAt: "2026-12-18T14:40:00Z" });
const ended = (visit: BoardVisit): BoardVisit => ({ ...visit, departedAt: "2026-12-18T14:58:00Z", outcome: "Sold" });
const person = customer360(1); // Jordan Sample

const user = () => userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
const advance = async (ms: number) => {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms);
  });
  await appSettled();
};
const push = (type: string, payload: object = {}, method: "notify" | "assigned" = "notify") => {
  act(() => {
    fakeRealtime().emitCrm(method, type, { rooftopId: storeId, ...payload });
  });
};
const pushStarted = (n = 1) => {
  push("crm.showroom.visit_started", { visitId: crmId("f6", n), salespersonId: p.riley, actorUserId: p.avery });
};
const pushEnded = (n = 1) => {
  push("crm.showroom.visit_ended", { visitId: crmId("f6", n), salespersonId: p.riley });
};
const connected = () =>
  waitFor(() => {
    expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
  });
const counts = (app: CrmAreaResult) => [paths.queue, paths.open, paths.board].map((path) => gets(app, path).length);
async function openLive(...given: Parameters<typeof openFloor>) {
  const app = openFloor(...given);
  await floorShown();
  await connected();
  return app;
}

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true });
});
afterEach(() => {
  vi.useRealTimers();
});

describe("Showroom: live updates", () => {
  it("A_walk_in_elsewhere_is_on_screen_after_the_pause", async () => {
    const app = await openLive([], { showroom: { queues: { [storeId]: queueOf(p.morgan, p.riley) } } });
    expect(counts(app)).toEqual([1, 1, 1]);
    walkIn(app.crm.state.showroom, storeId);
    pushStarted();
    push("crm.upqueue.changed");
    await advance(2500);
    expect(counts(app)).toEqual([1, 1, 1]);
    await advance(2500);
    expect(counts(app)).toEqual([2, 2, 2]);
    expect(visitors(here())).toEqual(["Jordan Sample"]);
    expect(screen.getByText("Next up: Riley Example")).toBeInTheDocument();
  });

  it("A_visit_handed_over_elsewhere_shows_its_new_salesperson_and_the_queue", async () => {
    const app = await openLive([jordan], { showroom: { queues: { [storeId]: queueOf([p.riley, "WithCustomer"], p.morgan) } } });
    app.crm.state.showroom.visits[storeId] = [{ ...jordan, salespersonId: p.morgan, salespersonName: "Morgan Example" }];
    app.crm.state.showroom.queues[storeId] = queueOf(p.riley, [p.morgan, "WithCustomer"]);
    push("crm.showroom.visit_handed_over", { visitId: jordan.id, fromUserId: p.riley, toUserId: p.morgan, actorUserId: p.avery });
    await advance(5000);
    expect(counts(app)).toEqual([2, 2, 2]);
    expect(here()).toHaveTextContent("With Morgan Example");
    expect(screen.getByText("Next up: Riley Example")).toBeInTheDocument();
  });

  it("A_queue_change_reads_the_queue_only", async () => {
    const app = await openLive([]);
    push("crm.upqueue.changed");
    await advance(5000);
    expect(counts(app)).toEqual([2, 1, 1]);
  });

  it("An_overnight_visit_that_ends_shows_in_the_earlier_day_on_screen", async () => {
    const overnight = visitOf(4, { arrivedAt: "2026-12-17T22:40:00Z" });
    const app = await openLive([overnight]);
    const day = screen.getByLabelText<HTMLInputElement>("Day");
    const u = user();
    await u.clear(day);
    await u.type(day, "2026-12-17");
    await floorShown();
    expect(visitors(left("17 Dec 2026"))).toEqual([]);
    app.crm.state.showroom.visits[storeId] = [ended(overnight)];
    pushEnded(4);
    await advance(5000);
    expect(visitors(left("17 Dec 2026"))).toEqual(["Sam Placeholder"]);
    expect(visitors(here())).toEqual([]);
  });

  it("Ten_pushes_close_together_read_each_list_once", async () => {
    const app = await openLive([]);
    for (let n = 1; n <= 10; n += 1) {
      pushStarted(n);
      push("crm.upqueue.changed");
      await advance(200);
    }
    expect(counts(app)).toEqual([1, 1, 1]);
    await advance(5000);
    expect(counts(app)).toEqual([2, 2, 2]);
    await advance(16_000);
    expect(counts(app)).toEqual([2, 2, 2]);
  });

  it.each([
    ["another_of_my_stores", crmStoreIds.harbor],
    ["a_store_I_cannot_see", crmId("d9", 9)],
  ])("A_push_for_%s_requests_nothing", async (_which, rooftopId) => {
    const [bay, harbor] = [crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" }), crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" })];
    const app = renderCrmArea("/crm/showroom", { stores: [bay, harbor] });
    await floorShown();
    await connected();
    const before = app.crm.showroomRequests.length;
    expect(before).toBe(3);
    push("crm.upqueue.changed", { rooftopId });
    push("crm.showroom.visit_started", { rooftopId, visitId: jordan.id, salespersonId: p.riley });
    push("crm.showroom.visit_ended", { rooftopId, visitId: jordan.id, salespersonId: p.riley });
    await advance(16_000);
    expect(app.crm.showroomRequests).toHaveLength(before);
  });

  it("With_no_time_zone_a_push_asks_for_no_day", async () => {
    const app = await openLive([jordan], { stores: [noZoneStore] });
    pushEnded();
    await advance(5000);
    expect(counts(app)).toEqual([2, 2, 0]);
  });

  it("Reconnecting_reads_the_three_lists_again", async () => {
    const app = await openLive([jordan]);
    act(() => {
      fakeRealtime().drop();
    });
    app.crm.state.showroom.visits[storeId] = [ended(jordan)];
    act(() => {
      fakeRealtime().restore();
      fakeRealtime().retryNow();
    });
    await connected();
    await advance(5000);
    expect(counts(app)).toEqual([2, 2, 2]);
    expect(visitors(here())).toEqual([]);
    expect(visitors(left())).toEqual(["Jordan Sample"]);
  });

  it("A_push_tries_a_failed_list_again_and_focus_is_not_lost", async () => {
    await openLive([jordan], { showroom: { failing: [failure("GET", paths.open, 503, "service-unavailable")] } });
    within(here()).getByRole("button", { name: "Try again" }).focus();
    pushStarted();
    await advance(5000);
    expect(visitors(here())).toEqual(["Jordan Sample"]);
    expect(hereHeading()).toHaveFocus();
  });
});

// Review Focus 5.
describe("Showroom: a push under an open dialog", () => {
  const dialog = (name: string) => screen.getByRole("dialog", { name });
  const press = (name: string, button: string) => within(dialog(name)).getByRole("button", { name: button });

  it("End_visit_stays_with_its_text_and_says_the_visit_has_ended", async () => {
    const app = await openLive([jordan, taylor]);
    const u = user();
    await u.click(screen.getByRole("button", { name: "End visit: Jordan Sample" }));
    const outcome = () => within(dialog("End visit")).getByRole("textbox", { name: /Outcome/ });
    await u.type(outcome(), "Left a dep");
    // Someone else's visit first: nothing changes here.
    app.crm.state.showroom.visits[storeId] = [jordan, ended(taylor)];
    pushEnded(2);
    await advance(5000);
    expect(outcome()).toHaveValue("Left a dep");
    expect(press("End visit", "End visit")).toBeInTheDocument();
    press("End visit", "End visit").focus();
    app.crm.state.showroom.visits[storeId] = [ended(jordan), ended(taylor)];
    pushEnded();
    await advance(5000);
    expect(within(dialog("End visit")).getByText("Someone already ended this visit.")).toBeInTheDocument();
    expect(outcome()).toHaveValue("Left a dep");
    expect(dialog("End visit").contains(document.activeElement)).toBe(true);
    await noAxeViolations();
    expect(writes(app)).toEqual([]);
  });

  it("End_visit_names_the_salesperson_the_visit_has_now", async () => {
    const app = await openLive([jordan]);
    await user().click(screen.getByRole("button", { name: "End visit: Jordan Sample" }));
    expect(dialog("End visit")).toHaveTextContent("Jordan Sample, with Riley Example.");
    app.crm.state.showroom.visits[storeId] = [{ ...jordan, salespersonId: p.morgan, salespersonName: "Morgan Example" }];
    push("crm.showroom.visit_handed_over", { visitId: jordan.id, fromUserId: p.riley, toUserId: p.morgan, actorUserId: p.avery });
    await advance(5000);
    expect(dialog("End visit")).toHaveTextContent("Jordan Sample, with Morgan Example.");
  });

  async function walkInDialog() {
    const app = await openLive([], { crm: { customers: [person] }, showroom: { queues: { [storeId]: queueOf(p.morgan, p.riley) } } });
    const u = user();
    await u.click(screen.getByRole("button", { name: "Log a walk-in" }));
    await appSettled();
    return { app, u, inside: within(dialog("Log a walk-in")) };
  }
  type Opened = Awaited<ReturnType<typeof walkInDialog>>;
  async function chooseJordan({ u, inside }: Opened) {
    await u.type(inside.getByRole("searchbox"), "Sample");
    await u.click(inside.getByRole("button", { name: "Search" }));
    await u.click(await inside.findByRole("button", { name: /^Jordan Sample/ }));
    await appSettled();
  }

  it("Log_a_walk_in_keeps_everything_typed_and_chosen", async () => {
    const { app, u, inside } = await walkInDialog();
    await u.click(inside.getByRole("radio", { name: "New customer" }));
    await u.type(inside.getByRole("textbox", { name: /^First name/ }), "Alex");
    await u.click(inside.getByRole("radio", { name: "Be-back" }));
    walkIn(app.crm.state.showroom, storeId);
    pushStarted();
    await advance(5000);
    expect(document.querySelectorAll("[data-row]")).toHaveLength(1);
    expect(inside.getByRole("textbox", { name: /^First name/ })).toHaveValue("Alex");
    expect(inside.getByRole("radio", { name: "Be-back" })).toBeChecked();
    // Who is next follows the queue.
    expect(inside.getByRole("radio", { name: "Next up: Riley Example" })).toBeChecked();
    expect(writes(app)).toEqual([]);
  });

  it("Log_a_walk_in_says_at_once_that_the_chosen_customer_is_here", async () => {
    const opened = await walkInDialog();
    const { app, inside } = opened;
    await chooseJordan(opened);
    inside.getByRole("button", { name: "Log walk-in" }).focus();
    app.crm.state.showroom.visits[storeId] = [visitOf(1, { customerId: person.id })];
    pushStarted();
    await advance(5000);
    expect(inside.getByText("Riley Example has been with this customer since 9:25 AM.")).toBeInTheDocument();
    expect(inside.queryByRole("button", { name: "Log walk-in" })).not.toBeInTheDocument();
    expect(dialog("Log a walk-in").contains(document.activeElement)).toBe(true);
  });
});
