import { focusManager, onlineManager } from "@tanstack/react-query";
import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaOptions } from "../../../test/crmArea";
import { heldLimits } from "../../../test/crmShowroomPage";
import { crmStore, crmStoreIds, exampleStore, managerCodes } from "../../../test/fixtures/crm";
import { queueOf, showroomPeople as p, visitOf, walkIn, type QueueMember, type ShowroomFailure } from "../../../test/fixtures/crmShowroom";
import { appSettled } from "../../../test/settled";

/**
 * The Showroom page and its up queue (CRM showroom design 5.1 and 5.2, `/crm/showroom`): who sees it, the queue's states, one's own
 * place, a manager's changes, refusals and unclear outcomes, focus and what is announced. The clock reads 10:00 AM Eastern on
 * 18 Dec 2026. Every person is made up; the signed-in one is Dana Example.
 */
type App = ReturnType<typeof renderCrmArea>;

const storeId = exampleStore.rooftopId;
const manager = crmStore({ ...exampleStore, roles: ["SalesManager"], permissions: managerCodes });
const reader = crmStore({ ...exampleStore, permissions: ["lead.read"] });
const changed = "The queue changed. It has been reloaded.";
const nobody = "Nobody is available. A walk-in needs a named salesperson.";
const queuePath = `/api/showroom/${storeId}/up-queue`;

function openShowroom(queue: QueueMember[], options: CrmAreaOptions & { failing?: ShowroomFailure[] } = {}): App {
  const { failing, ...rest } = options;
  return renderCrmArea("/crm/showroom", { ...rest, crm: { showroom: { queues: { [storeId]: queue }, failing: failing ?? [] }, ...rest.crm } });
}
const openAsManager = (queue: QueueMember[], options: CrmAreaOptions & { failing?: ShowroomFailure[] } = {}) => openShowroom(queue, { stores: [manager], ...options });

const list = () => screen.findByRole("list", { name: "Up queue, in order" });
const rows = () => within(screen.getByRole("list", { name: "Up queue, in order" })).getAllByRole("listitem");
const names = () => rows().map((row) => /(Dana Example|Morgan Example|Riley Example|Avery Fictional|Pat Sample)/.exec(row.textContent)?.[0]);
const rowOf = (name: string) => {
  const row = rows().find((r) => r.textContent.includes(name));
  if (row === undefined) throw new Error(`No row for ${name}`);
  return row;
};
const button = (name: string) => screen.getByRole("button", { name });
const status = () => screen.getByTestId("queue-status");
const heading = () => screen.getByRole("heading", { level: 2, name: "Up queue" });
const writes = (app: App) => app.crm.showroomRequests.filter((r) => r.method !== "GET");
const reads = (app: App) => app.crm.showroomRequests.filter((r) => r.method === "GET" && r.path.endsWith("/up-queue"));
const meReads = (app: App) => app.account.requests.filter((r) => r.path === "/api/me").length;
const cannot = (app: App, ...ids: string[]) => {
  for (const id of ids) {
    const person = app.crm.state.showroom.people[id];
    if (person !== undefined) person.canTakeCustomers = false;
  }
};
const failure = (method: string, path: string, code: number, slug: string, extra: Partial<ShowroomFailure> = {}): ShowroomFailure => ({ method, path, status: code, slug, times: 1, ...extra });
const returnToWindow = () => {
  act(() => {
    focusManager.setFocused(false);
    focusManager.setFocused(true);
  });
};

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

describe("Showroom: who sees it", () => {
  it("Menu_entry_and_direct_visit_follow_lead_read_at_the_selected_store", async () => {
    const user = userEvent.setup();
    const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", permissions: ["customer.read"] });
    const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
    const app = renderCrmArea("/crm/showroom", { stores: [harbor, bay], crm: { showroom: { queues: { [crmStoreIds.bay]: queueOf(p.riley) } } } });
    const link = () => within(screen.getByRole("navigation", { name: "Main menu" })).queryByRole("link", { name: "Showroom" });
    await list();
    expect(screen.getByRole("heading", { level: 1, name: "Showroom" })).toBeInTheDocument();
    expect(link()).toHaveAttribute("href", "/crm/showroom");
    expect(link()).toHaveAttribute("aria-current", "page");
    expect(document.title).toContain("Showroom");
    const before = app.crm.showroomRequests.length;
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(link()).not.toBeInTheDocument();
    await noAxeViolations();
    expect(app.crm.showroomRequests).toHaveLength(before);
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Bay Motors");
    await list();
    expect(link()).toBeInTheDocument();
  });

  it("Someone_without_lead_read_gets_not_found_and_nothing_is_read", async () => {
    const app = openShowroom(queueOf(p.riley), { stores: [crmStore({ ...exampleStore, permissions: ["customer.read"] })] });
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    await appSettled();
    expect(app.crm.showroomRequests).toEqual([]);
  });
});

describe("Showroom: the queue", () => {
  it("Loading_says_so", async () => {
    const app = openShowroom(queueOf(p.riley));
    const held = app.crm.hold("GET", queuePath);
    await held.arrived;
    expect(screen.getByRole("status", { name: "Loading the up queue" })).toBeInTheDocument();
    expect(screen.queryByText(nobody)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    await list();
  });

  it("Empty_says_nobody_is_in_it_and_offers_to_join", async () => {
    openShowroom([]);
    expect(await screen.findByText("Nobody is in the up queue.")).toBeInTheDocument();
    expect(screen.getByText(nobody)).toBeInTheDocument();
    expect(button("Join the queue")).toBeInTheDocument();
    expect(screen.queryByRole("list", { name: "Up queue, in order" })).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("Members_in_order_with_number_name_and_status_words", async () => {
    openShowroom(queueOf([p.avery, "Away"], p.morgan, p.me, [p.riley, "WithCustomer"]));
    await list();
    expect(rows().map((r) => within(r).getByTestId("queue-place").textContent)).toEqual(["1", "2", "3", "4"]);
    expect(names()).toEqual(["Avery Fictional", "Morgan Example", "Dana Example", "Riley Example"]);
    expect(rowOf("Avery Fictional")).toHaveTextContent("Away");
    expect(rowOf("Morgan Example")).toHaveTextContent("Available");
    expect(rowOf("Dana Example")).toHaveTextContent("Dana Example (you)");
    expect(rowOf("Riley Example")).toHaveTextContent("With a customer");
    expect(screen.getByText("Next up: Morgan Example")).toBeInTheDocument();
    // The store and its day; the viewer is in the store's own zone, so no line about time zones.
    expect(screen.getByText("Example Motors, 18 Dec 2026")).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 2, name: "In the showroom now" })).toBeInTheDocument();
    expect(document.body.textContent).not.toMatch(/00000000-|rooftop/i);
    await noAxeViolations();
  });

  it("The_day_is_the_store_s_and_there_is_none_without_a_time_zone", async () => {
    // 1:00 AM on 19 Dec in Eastern Time; still 18 Dec for the viewer.
    const app = openShowroom(queueOf(p.riley), { now: () => new Date("2026-12-19T06:00:00Z"), viewerZone: "America/Los_Angeles" });
    await list();
    expect(screen.getByText("Example Motors, 19 Dec 2026")).toBeInTheDocument();
    expect(screen.getByText("Times are in Eastern Time, the store's time zone.")).toBeInTheDocument();
    app.unmount();
    openShowroom(queueOf(p.riley), { stores: [crmStore({ ...exampleStore, timeZone: "" })] });
    await list();
    expect(within(screen.getByRole("main")).getByText("Example Motors")).toBeInTheDocument();
    expect(screen.queryByText(/Dec 2026/)).not.toBeInTheDocument();
    expect(screen.getByText("This store has no time zone set. Times are in your own time zone.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("Nobody_available_says_a_walk_in_needs_a_name", async () => {
    openShowroom(queueOf([p.avery, "Away"], [p.riley, "WithCustomer"]));
    await list();
    expect(screen.getByText(nobody)).toBeInTheDocument();
    expect(screen.queryByText(/^Next up/)).not.toBeInTheDocument();
    await noAxeViolations();
  });

  // Review Focus 4.
  it("A_member_who_cannot_take_customers_says_so_is_never_next_up_and_can_be_removed", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.avery, [p.pat, "Away"], [p.morgan, "WithCustomer"], p.riley));
    cannot(app, p.avery, p.pat, p.morgan);
    await list();
    const line = "Cannot take customers here";
    // In place of "Available"; under the status otherwise (ruling Q6).
    expect(rowOf("Avery Fictional")).toHaveTextContent(line);
    expect(rowOf("Avery Fictional")).not.toHaveTextContent("Available");
    expect(within(rowOf("Pat Sample")).getByText("Away")).toBeInTheDocument();
    expect(within(rowOf("Pat Sample")).getByText(line)).toBeInTheDocument();
    expect(within(rowOf("Morgan Example")).getByText("With a customer")).toBeInTheDocument();
    expect(within(rowOf("Morgan Example")).getByText(line)).toBeInTheDocument();
    expect(rowOf("Riley Example")).not.toHaveTextContent(line);
    // The same person the server gives an unnamed walk-in to.
    expect(screen.getByText("Next up: Riley Example")).toBeInTheDocument();
    await noAxeViolations();
    expect(walkIn(app.crm.state.showroom, storeId)).toBe(p.riley);
    await user.click(button("Remove: Avery Fictional"));
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Remove" }));
    await waitFor(() => {
      expect(names()).not.toContain("Avery Fictional");
    });
    expect(screen.getByText(nobody)).toBeInTheDocument();
  });

  it("A_503_says_names_cannot_be_read_and_Try_again_reads", async () => {
    const user = userEvent.setup();
    const app = openShowroom(queueOf(p.riley), { failing: [failure("GET", "/up-queue", 503, "service-unavailable")] });
    expect(await screen.findByRole("heading", { name: "The names in the up queue cannot be read right now." })).toBeInTheDocument();
    expect(screen.getByText("Try again in a few minutes.")).toBeInTheDocument();
    expect(reads(app)).toHaveLength(1);
    await noAxeViolations();
    // A failed first read is not read again by coming back to the window: only by Try again.
    try {
      returnToWindow();
      await appSettled();
      expect(reads(app)).toHaveLength(1);
    } finally {
      focusManager.setFocused(undefined);
    }
    await user.click(button("Try again"));
    await list();
    expect(heading()).toHaveFocus();
  });

  it("A_failed_first_read_says_the_queue_could_not_be_loaded", async () => {
    openShowroom(queueOf(p.riley), { failing: [failure("GET", "/up-queue", 500, "server-error", { times: 3 })] });
    expect(await screen.findByRole("heading", { name: "The up queue could not be loaded" })).toBeInTheDocument();
    await noAxeViolations();
  });

  it("A_failed_re_read_keeps_the_rows_and_says_so", async () => {
    const user = userEvent.setup();
    const app = openShowroom(queueOf(p.riley));
    await list();
    app.crm.state.showroom.failing = [failure("GET", "/up-queue", 503, "service-unavailable")];
    try {
      returnToWindow();
      expect(await screen.findByText("The up queue could not be read again. It may have changed.")).toBeInTheDocument();
      expect(names()).toEqual(["Riley Example"]);
      await noAxeViolations();
      await user.click(button("Try again"));
      await waitFor(() => {
        expect(screen.queryByText(/could not be read again/)).not.toBeInTheDocument();
      });
      expect(heading()).toHaveFocus();
    } finally {
      focusManager.setFocused(undefined);
    }
  });

  it("Returning_to_the_window_reads_again", async () => {
    const app = openShowroom(queueOf(p.riley, p.morgan));
    await list();
    // Someone was disabled meanwhile: no push says so.
    cannot(app, p.riley);
    try {
      returnToWindow();
      expect(await screen.findByText("Next up: Morgan Example")).toBeInTheDocument();
    } finally {
      focusManager.setFocused(undefined);
    }
  });

  it("The_queue_is_read_again_every_minute_while_the_tab_is_visible", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const app = openShowroom(queueOf(p.riley, p.morgan));
      await list();
      cannot(app, p.riley);
      const pass = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });
      await pass(50_000);
      expect(reads(app)).toHaveLength(1);
      await pass(10_500);
      expect(await screen.findByText("Next up: Morgan Example")).toBeInTheDocument();
      expect(reads(app)).toHaveLength(2);
      act(() => {
        focusManager.setFocused(false);
      });
      await pass(180_000);
      expect(reads(app)).toHaveLength(2);
    } finally {
      focusManager.setFocused(undefined);
      vi.useRealTimers();
    }
  });

  it("A_403_on_the_read_reads_who_I_am_again_and_the_guard_takes_over", async () => {
    const app = openShowroom(queueOf(p.riley));
    const held = app.crm.hold("GET", queuePath);
    await held.arrived;
    app.setStores([crmStore({ ...exampleStore, permissions: ["customer.read"] })]);
    held.release();
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(reads(app)).toHaveLength(1);
  });
});

describe("Showroom: which controls", () => {
  const own = ["Join the queue", "Leave the queue", "Step away", "I'm back"];
  const shownOwn = () => own.filter((name) => screen.queryByRole("button", { name }) !== null);

  it.each<[string, QueueMember[], string[]]>([
    ["not a member", queueOf(p.riley), ["Join the queue"]],
    ["Available", queueOf(p.riley, p.me), ["Leave the queue", "Step away"]],
    ["Away", queueOf(p.riley, [p.me, "Away"]), ["Leave the queue", "I'm back"]],
    ["With a customer", queueOf(p.riley, [p.me, "WithCustomer"]), ["Leave the queue", "Step away"]],
  ])("My_own_actions_when_%s_and_no_manager_controls", async (_state, queue, expected) => {
    openShowroom(queue);
    await list();
    expect(shownOwn()).toEqual(expected);
    expect(screen.queryByRole("button", { name: /^(Move|Remove)/ })).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("A_reader_has_no_controls", async () => {
    openShowroom(queueOf(p.riley, p.me), { stores: [reader] });
    await list();
    expect(within(screen.getByRole("main")).queryByRole("button")).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("A_manager_moves_anyone_but_not_past_an_end", async () => {
    openAsManager(queueOf(p.riley, p.me, p.morgan));
    await list();
    const controls = (name: string) => within(rowOf(name)).getAllByRole("button").map((b) => b.getAttribute("aria-label"));
    expect(controls("Riley Example")).toEqual(["Move down: Riley Example", "Remove: Riley Example"]);
    expect(controls("Dana Example")).toEqual(["Move up: Dana Example", "Move down: Dana Example", "Remove: Dana Example"]);
    expect(controls("Morgan Example")).toEqual(["Move up: Morgan Example", "Remove: Morgan Example"]);
    expect(button("Move up: Morgan Example")).toHaveTextContent(/^Move up$/);
    expect(shownOwn()).toEqual(["Leave the queue", "Step away"]);
    await noAxeViolations();
  });
});

describe("Showroom: my own place", () => {
  it("Join_step_away_come_back_and_leave_each_say_so_and_keep_focus_on_what_replaced_the_button", async () => {
    const user = userEvent.setup();
    const app = openShowroom(queueOf(p.riley));
    await list();
    await user.click(button("Join the queue"));
    await waitFor(() => {
      expect(status()).toHaveTextContent("You joined the queue, at number 2.");
    });
    expect(names()).toEqual(["Riley Example", "Dana Example"]);
    await waitFor(() => {
      expect(button("Leave the queue")).toHaveFocus();
    });
    await user.click(button("Step away"));
    await waitFor(() => {
      expect(status()).toHaveTextContent("You are marked as away.");
    });
    await waitFor(() => {
      expect(button("I'm back")).toHaveFocus();
    });
    expect(rowOf("Dana Example")).toHaveTextContent("Away");
    await user.click(button("I'm back"));
    await waitFor(() => {
      expect(status()).toHaveTextContent("You are back in the queue.");
    });
    await waitFor(() => {
      expect(button("Step away")).toHaveFocus();
    });
    await user.click(button("Leave the queue"));
    await waitFor(() => {
      expect(status()).toHaveTextContent("You left the queue.");
    });
    await waitFor(() => {
      expect(button("Join the queue")).toHaveFocus();
    });
    expect(names()).toEqual(["Riley Example"]);
    expect(writes(app).map((r) => r.path.split("/").at(-1))).toEqual(["join", "away", "back", "leave"]);
    // Each answer replaced the queue: nothing was read again.
    expect(reads(app)).toHaveLength(1);
    await noAxeViolations();
  });

  it("A_409_on_my_own_action_reloads_the_queue_and_says_so", async () => {
    const user = userEvent.setup();
    const app = openShowroom(queueOf(p.riley, p.me));
    await list();
    // A manager removed me a moment ago.
    app.crm.state.showroom.queues[storeId] = queueOf(p.riley);
    await user.click(button("Step away"));
    expect(await within(status()).findByText(changed)).toBeInTheDocument();
    expect(names()).toEqual(["Riley Example"]);
    await waitFor(() => {
      expect(button("Join the queue")).toHaveFocus();
    });
    expect(writes(app)).toHaveLength(1);
    await noAxeViolations();
  });

  it("A_404_on_my_own_action_is_lost_access", async () => {
    const user = userEvent.setup();
    const elsewhere = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
    // "Example Motors" is chosen: Bay is first by name.
    const app = openShowroom(queueOf(p.riley, p.me), { stores: [exampleStore, elsewhere] });
    await user.selectOptions(await screen.findByRole("combobox", { name: "Store" }), "Example Motors");
    await list();
    app.setStores([reader, elsewhere]);
    await user.click(button("Leave the queue"));
    expect(await within(status()).findByText("You no longer have access to this.")).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.queryByRole("button", { name: "Leave the queue" })).not.toBeInTheDocument();
    });
    expect(heading()).toHaveFocus();
    expect(screen.queryByText(changed)).not.toBeInTheDocument();
  });
});

describe("Showroom: a manager's changes", () => {
  it("A_move_keeps_focus_on_the_same_person_and_is_announced", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan, p.avery, p.pat));
    await list();
    expect(status()).toHaveAttribute("role", "status");
    expect(status()).toBeEmptyDOMElement();
    await user.click(button("Move up: Avery Fictional"));
    await waitFor(() => {
      expect(status()).toHaveTextContent("Avery Fictional is now number 2 in the queue.");
    });
    expect(names()).toEqual(["Riley Example", "Avery Fictional", "Morgan Example", "Pat Sample"]);
    expect(button("Move up: Avery Fictional")).toHaveFocus();
    expect(writes(app)[0]?.body).toEqual({ userId: p.avery, direction: "up", passingUserId: p.morgan });
    // To the top: Move up is gone, so the same person's Move down has focus.
    await user.keyboard("{Enter}");
    await waitFor(() => {
      expect(button("Move down: Avery Fictional")).toHaveFocus();
    });
    expect(status()).toHaveTextContent("Avery Fictional is now number 1 in the queue.");
    await user.keyboard("{Enter}");
    await waitFor(() => {
      expect(names()).toEqual(["Riley Example", "Avery Fictional", "Morgan Example", "Pat Sample"]);
    });
    expect(writes(app).at(-1)?.body).toEqual({ userId: p.avery, direction: "down", passingUserId: p.riley });
    expect(button("Move down: Avery Fictional")).toHaveFocus();
    await noAxeViolations();
  });

  // Review Focus 1.
  it("A_stale_move_sends_the_neighbour_shown_is_refused_and_the_walk_in_stands", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf([p.avery, "Away"], p.riley, p.morgan));
    await list();
    expect(walkIn(app.crm.state.showroom, storeId)).toBe(p.riley);
    // Still the old screen: Morgan under Riley.
    await user.click(button("Move up: Morgan Example"));
    expect(await within(status()).findByText(changed)).toBeInTheDocument();
    expect(writes(app).map((r) => r.body)).toEqual([{ userId: p.morgan, direction: "up", passingUserId: p.riley }]);
    expect(names()).toEqual(["Avery Fictional", "Morgan Example", "Riley Example"]);
    expect(rowOf("Riley Example")).toHaveTextContent("With a customer");
    expect(app.crm.state.showroom.queues[storeId]?.at(-1)).toEqual({ userId: p.riley, status: "WithCustomer" });
    await waitFor(() => {
      expect(button("Move up: Morgan Example")).toHaveFocus();
    });
    await noAxeViolations();
    expect(writes(app)).toHaveLength(1);
  });

  it("The_same_refusal_twice_is_announced_twice", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan, p.avery));
    await list();
    app.crm.state.showroom.failing = [failure("POST", "/move", 409, "conflict", { times: 2 })];
    await user.click(button("Move up: Avery Fictional"));
    await within(status()).findByText(changed);
    const held = app.crm.hold("POST", `${queuePath}/move`);
    await user.click(button("Move up: Avery Fictional"));
    await held.arrived;
    expect(status()).toBeEmptyDOMElement();
    held.release();
    expect(await within(status()).findByText(changed)).toBeInTheDocument();
  });

  it("A_404_on_a_move_reloads_reads_who_I_am_and_focus_goes_to_the_row_in_that_place", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan, p.avery));
    await list();
    app.crm.state.showroom.queues[storeId] = queueOf(p.riley, p.avery);
    const before = meReads(app);
    await user.click(button("Move up: Morgan Example"));
    expect(await within(status()).findByText(changed)).toBeInTheDocument();
    await waitFor(() => {
      expect(button("Move up: Avery Fictional")).toHaveFocus();
    });
    await waitFor(() => {
      expect(meReads(app)).toBe(before + 1);
    });
    await appSettled();
    expect(meReads(app)).toBe(before + 1);
  });

  it("A_refusal_whose_re_read_fails_does_not_claim_it_reloaded", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan));
    await list();
    app.crm.state.showroom.failing = [failure("POST", "/move", 409, "conflict"), failure("GET", "/up-queue", 503, "service-unavailable")];
    await user.click(button("Move up: Morgan Example"));
    expect(await within(status()).findByText("The queue changed, and it could not be read again.")).toBeInTheDocument();
    expect(screen.queryByText(changed)).not.toBeInTheDocument();
    await noAxeViolations();
    await user.click(button("Try again"));
    // Once it has been read, neither line is true any more.
    await waitFor(() => {
      expect(screen.queryByText(/could not be read again/)).not.toBeInTheDocument();
    });
  });

  it("An_unclear_outcome_reads_again_says_so_and_sends_nothing_again", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan, p.avery));
    await list();
    app.crm.state.showroom.failing = [failure("POST", "/move", 500, "server-error", { afterCommit: true })];
    await user.click(button("Move up: Avery Fictional"));
    expect(await within(status()).findByText("We could not tell whether the queue was changed.")).toBeInTheDocument();
    expect(status()).toHaveTextContent("The queue was read again. Check it before you try again.");
    expect(names()).toEqual(["Riley Example", "Avery Fictional", "Morgan Example"]);
    await noAxeViolations();
    expect(writes(app)).toHaveLength(1);
    expect(reads(app)).toHaveLength(2);
    expect(button("Move up: Avery Fictional")).toHaveFocus();
  });

  it("A_503_on_a_change_says_it_was_not_changed", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan));
    await list();
    app.crm.state.showroom.failing = [failure("POST", "/move", 503, "service-unavailable")];
    await user.click(button("Move up: Morgan Example"));
    expect(await within(status()).findByText("The queue was not changed.")).toBeInTheDocument();
    expect(status()).toHaveTextContent("Names cannot be read right now. Try again in a few minutes.");
    expect(names()).toEqual(["Riley Example", "Morgan Example"]);
    await noAxeViolations();
    expect(writes(app)).toHaveLength(1);
  });

  it("A_403_after_a_role_change_reads_who_I_am_again_and_the_controls_go", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan));
    await list();
    app.setStores([exampleStore]);
    await user.click(button("Move up: Morgan Example"));
    expect(await within(status()).findByText("You no longer have access to this.")).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.queryByRole("button", { name: /^(Move|Remove)/ })).not.toBeInTheDocument();
    });
    // A salesperson still: their own action is there and has focus.
    expect(button("Join the queue")).toHaveFocus();
    await noAxeViolations();
  });

  it("While_one_change_runs_no_other_button_sends", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan, p.me));
    await list();
    const held = app.crm.hold("POST", `${queuePath}/move`);
    await user.click(button("Move up: Morgan Example"));
    await held.arrived;
    const all = within(screen.getByRole("region", { name: "Up queue" })).getAllByRole("button");
    for (const each of all) {
      expect(each).toHaveAttribute("aria-disabled", "true");
      expect(each).toBeEnabled();
    }
    for (const each of all) await user.click(each);
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(writes(app)).toHaveLength(1);
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    await waitFor(() => {
      expect(names()).toEqual(["Morgan Example", "Riley Example", "Dana Example"]);
    });
    await appSettled();
    expect(writes(app)).toHaveLength(1);
    expect(button("Leave the queue")).not.toHaveAttribute("aria-disabled");
  });

  it("Two_presses_before_the_screen_has_changed_send_one", async () => {
    const app = openAsManager(queueOf(p.riley, p.morgan, p.me));
    await list();
    act(() => {
      button("Move up: Morgan Example").click();
      button("Leave the queue").click();
    });
    await waitFor(() => {
      expect(names()).toEqual(["Morgan Example", "Riley Example", "Dana Example"]);
    });
    await appSettled();
    expect(writes(app)).toHaveLength(1);
  });

  it("A_poll_already_on_its_way_never_puts_the_old_queue_back", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan));
    await list();
    const poll = app.crm.hold("GET", queuePath);
    try {
      returnToWindow();
      await poll.arrived;
      // What the poll will answer is read when it is released: make it the old order again.
      await user.click(button("Move up: Morgan Example"));
      await waitFor(() => {
        expect(names()).toEqual(["Morgan Example", "Riley Example"]);
      });
      app.crm.state.showroom.queues[storeId] = queueOf(p.riley, p.morgan);
      poll.release();
      await appSettled();
      expect(names()).toEqual(["Morgan Example", "Riley Example"]);
    } finally {
      focusManager.setFocused(undefined);
    }
  });

  it("A_row_that_goes_in_a_re_read_does_not_leave_focus_on_the_body", async () => {
    const app = openAsManager(queueOf(p.riley, p.morgan, p.avery));
    await list();
    act(() => {
      button("Remove: Avery Fictional").focus();
    });
    app.crm.state.showroom.queues[storeId] = queueOf(p.riley, p.morgan);
    try {
      returnToWindow();
      await waitFor(() => {
        expect(names()).toEqual(["Riley Example", "Morgan Example"]);
      });
    } finally {
      focusManager.setFocused(undefined);
    }
    expect(button("Remove: Morgan Example")).toHaveFocus();
  });

  it("A_re_read_never_takes_focus_from_elsewhere", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan));
    await list();
    await user.click(button("Move up: Morgan Example"));
    await waitFor(() => {
      expect(names()).toEqual(["Morgan Example", "Riley Example"]);
    });
    // The person clicked an empty part of the page: nothing has focus, and that is their choice.
    await user.click(document.body);
    expect(document.body).toHaveFocus();
    app.crm.state.showroom.queues[storeId] = queueOf(p.riley);
    try {
      returnToWindow();
      await waitFor(() => {
        expect(names()).toEqual(["Riley Example"]);
      });
    } finally {
      focusManager.setFocused(undefined);
    }
    expect(document.body).toHaveFocus();
  });
});

describe("Showroom: what is said stays true", () => {
  const notRead = "We could not read the queue again. Check your connection, then reload the page.";
  const unclear = "We could not tell whether the queue was changed.";
  const lost = (method: string, path: string) => failure(method, path, 0, "", { afterCommit: true });

  it("A_change_whose_answer_never_came_is_unclear", async () => {
    const user = userEvent.setup();
    const app = openShowroom(queueOf(p.riley), { failing: [lost("POST", "/join")] });
    await list();
    await user.click(button("Join the queue"));
    expect(await within(status()).findByText(unclear)).toBeInTheDocument();
    expect(status()).toHaveTextContent("The queue was read again. Check it before you try again.");
    expect(names()).toEqual(["Riley Example", "Dana Example"]);
    expect(writes(app)).toHaveLength(1);
  });

  it("Offline_it_does_not_claim_the_queue_was_read_again_and_the_line_goes_once_it_was", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan, p.avery), { failing: [lost("POST", "/move")] });
    await list();
    try {
      onlineManager.setOnline(false);
      await user.click(button("Move up: Avery Fictional"));
      expect(await within(status()).findByText(unclear)).toBeInTheDocument();
      expect(status()).toHaveTextContent(notRead);
      expect(screen.queryByText(/was read again/)).not.toBeInTheDocument();
      expect(reads(app)).toHaveLength(1);
      await noAxeViolations();
      act(() => {
        onlineManager.setOnline(true);
      });
      await waitFor(() => {
        expect(names()).toEqual(["Riley Example", "Avery Fictional", "Morgan Example"]);
      });
      expect(status()).toBeEmptyDOMElement();
    } finally {
      onlineManager.setOnline(true);
    }
  });

  it("A_connection_lost_during_the_re_read_does_not_leave_the_change_running", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan), { failing: [lost("POST", "/move")] });
    await list();
    const held = app.crm.hold("GET", queuePath);
    try {
      await user.click(button("Move up: Morgan Example"));
      await held.arrived;
      app.crm.state.showroom.failing = [failure("GET", "/up-queue", 0, "")];
      onlineManager.setOnline(false);
      held.release();
      expect(await within(status()).findByText(notRead)).toBeInTheDocument();
      expect(button("Join the queue")).not.toHaveAttribute("aria-disabled");
    } finally {
      onlineManager.setOnline(true);
    }
    await waitFor(() => {
      expect(names()).toEqual(["Morgan Example", "Riley Example"]);
    });
  });

  it("In_the_Remove_dialog_too", async () => {
    const user = userEvent.setup();
    openAsManager(queueOf(p.riley, p.morgan), { failing: [lost("DELETE", p.morgan)] });
    await list();
    await user.click(button("Remove: Morgan Example"));
    const dialog = screen.getByRole("dialog");
    try {
      onlineManager.setOnline(false);
      await user.click(within(dialog).getByRole("button", { name: "Remove" }));
      expect(await within(dialog).findByText(notRead)).toBeInTheDocument();
      act(() => {
        onlineManager.setOnline(true);
      });
      // Read now, and they are gone: only Close is left.
      expect(await within(dialog).findByText("The queue was read again. Check it before you try again.")).toBeInTheDocument();
      expect(within(dialog).getAllByRole("button").map((b) => b.textContent)).toEqual(["Close"]);
    } finally {
      onlineManager.setOnline(true);
    }
  });

  it("A_line_about_a_place_goes_when_a_later_read_changes_the_queue", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan, p.avery));
    await list();
    await user.click(button("Move up: Avery Fictional"));
    const line = "Avery Fictional is now number 2 in the queue.";
    expect(await within(status()).findByText(line)).toBeInTheDocument();
    try {
      returnToWindow();
      await waitFor(() => {
        expect(reads(app)).toHaveLength(2);
      });
      await appSettled();
      // The same queue: still true.
      expect(within(status()).getByText(line)).toBeInTheDocument();
      app.crm.state.showroom.queues[storeId] = queueOf(p.riley, p.morgan, p.avery);
      returnToWindow();
      await waitFor(() => {
        expect(names()).toEqual(["Riley Example", "Morgan Example", "Avery Fictional"]);
      });
      expect(status()).toBeEmptyDOMElement();
    } finally {
      focusManager.setFocused(undefined);
    }
  });

  it("A_read_begun_during_a_change_never_replaces_its_answer", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan));
    await list();
    const move = app.crm.hold("POST", `${queuePath}/move`);
    await user.click(button("Move up: Morgan Example"));
    await move.arrived;
    const read = app.crm.hold("GET", queuePath);
    try {
      returnToWindow();
      await read.arrived;
      move.release();
      await waitFor(() => {
        expect(names()).toEqual(["Morgan Example", "Riley Example"]);
      });
      app.crm.state.showroom.queues[storeId] = queueOf(p.riley, p.morgan);
      read.release();
      await appSettled();
      expect(names()).toEqual(["Morgan Example", "Riley Example"]);
    } finally {
      focusManager.setFocused(undefined);
    }
  });

  it("After_a_failed_first_read_there_is_no_minute_read", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const app = openShowroom(queueOf(p.riley), { failing: [failure("GET", "/up-queue", 503, "service-unavailable")] });
      await screen.findByRole("heading", { name: "The names in the up queue cannot be read right now." });
      await act(async () => {
        await vi.advanceTimersByTimeAsync(180_000);
      });
      expect(reads(app)).toHaveLength(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it("Who_I_am_is_read_once_however_long_the_reads_are_refused", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const app = openShowroom(queueOf(p.riley));
      await list();
      const before = meReads(app);
      app.crm.state.showroom.failing = [failure("GET", "/up-queue", 403, "forbidden", { times: 100 })];
      await act(async () => {
        await vi.advanceTimersByTimeAsync(240_000);
      });
      expect(reads(app).length).toBeGreaterThanOrEqual(4);
      expect(meReads(app)).toBe(before + 1);
    } finally {
      vi.useRealTimers();
    }
  });
});

describe("Showroom: Remove", () => {
  const dialog = () => screen.getByRole("dialog", { name: "Remove Morgan Example from the queue?" });
  const press = (name: string) => within(dialog()).getByRole("button", { name });

  it("Remove_asks_first_and_Cancel_changes_nothing", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan));
    await list();
    await user.click(button("Remove: Morgan Example"));
    expect(dialog()).toHaveTextContent("They can join again themselves.");
    await noAxeViolations();
    await user.click(press("Cancel"));
    await waitFor(() => {
      expect(button("Remove: Morgan Example")).toHaveFocus();
    });
    expect(writes(app)).toEqual([]);
  });

  it.each<[string, QueueMember[], string]>([
    ["the_next_row", queueOf(p.riley, p.morgan, p.avery), "Remove: Avery Fictional"],
    ["the_row_before_when_it_was_last", queueOf(p.riley, p.morgan), "Remove: Riley Example"],
    ["Join_when_nobody_is_left", queueOf(p.morgan), "Join the queue"],
  ])("After_Remove_focus_goes_to_%s", async (_where, queue, target) => {
    const user = userEvent.setup();
    const app = openAsManager(queue);
    await list();
    await user.click(button("Remove: Morgan Example"));
    await user.click(press("Remove"));
    // Shown and announced.
    expect(await screen.findAllByText("Morgan Example was removed from the queue.")).not.toHaveLength(0);
    await waitFor(() => {
      expect(button(target)).toHaveFocus();
    });
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(writes(app)).toEqual([{ method: "DELETE", path: `${queuePath}/${p.morgan}`, body: undefined }]);
    await noAxeViolations();
  });

  // Final review B, I2.
  it("A_change_that_is_never_answered_lets_go_after_its_time_limit_and_the_next_one_goes_through", async () => {
    const user = userEvent.setup();
    const limits = heldLimits();
    const app = openAsManager(queueOf(p.riley, p.me));
    await list();
    app.crm.hold("POST", `${queuePath}/away`);
    await user.click(button("Step away"));
    await waitFor(() => {
      expect(writes(app)).toHaveLength(1);
    });
    expect(button("Step away")).toHaveAttribute("aria-disabled", "true");
    limits.pass();
    expect(await screen.findByText("We could not tell whether the queue was changed.")).toBeInTheDocument();
    expect(screen.getByText("The queue was read again. Check it before you try again.")).toBeInTheDocument();
    await user.click(button("Step away"));
    expect(await screen.findByText("You are marked as away.")).toBeInTheDocument();
    expect(writes(app)).toHaveLength(2);
  });

  it("While_something_else_is_saved_at_the_store_Remove_waits_and_says_so", async () => {
    const user = userEvent.setup();
    const visit = visitOf(1);
    const queue = queueOf([p.riley, "WithCustomer"], p.morgan, p.me);
    const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" });
    const app = openAsManager(queue, { stores: [manager, harbor], crm: { showroom: { queues: { [storeId]: queue }, visits: { [storeId]: [visit] } } } });
    await list();
    const held = app.crm.hold("POST", `/api/showroom/visits/${visit.id}/handover`);
    await user.click(await screen.findByRole("button", { name: "Hand to the next person up: Jordan Sample" }));
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Hand over" }));
    await held.arrived;
    // To another store and back: the dialog has gone, and the handover still runs.
    for (const store of [harbor.rooftopId, storeId]) {
      fireEvent.change(screen.getByRole("combobox", { name: "Store", hidden: true }), { target: { value: store } });
    }
    await user.click(await screen.findByRole("button", { name: "Remove: Riley Example" }));
    const dialog = within(screen.getByRole("dialog"));
    expect(dialog.getByText("Another change at this store is still being saved.")).toBeInTheDocument();
    await user.click(dialog.getByRole("button", { name: "Remove" }));
    expect(writes(app)).toHaveLength(1);
    held.release();
    await waitFor(() => {
      expect(dialog.getByRole("button", { name: "Remove" })).not.toHaveAttribute("aria-disabled");
    });
  });

  it("Someone_already_gone_is_said_in_the_dialog_which_leaves_only_Close", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan, p.avery));
    await list();
    await user.click(button("Remove: Morgan Example"));
    app.crm.state.showroom.queues[storeId] = queueOf(p.riley, p.avery);
    await user.click(press("Remove"));
    expect(await within(dialog()).findByText(changed)).toBeInTheDocument();
    expect(within(dialog()).getAllByRole("button").map((b) => b.textContent)).toEqual(["Close"]);
    expect(dialog().contains(document.activeElement)).toBe(true);
    await noAxeViolations();
    await user.click(press("Close"));
    await waitFor(() => {
      expect(button("Remove: Avery Fictional")).toHaveFocus();
    });
    expect(writes(app)).toHaveLength(1);
  });

  it("The_dialog_stays_when_the_row_leaves_the_list_under_it", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan));
    await list();
    await user.click(button("Remove: Morgan Example"));
    app.crm.state.showroom.queues[storeId] = queueOf(p.riley);
    try {
      returnToWindow();
      await waitFor(() => {
        expect(reads(app)).toHaveLength(2);
      });
      await appSettled();
    } finally {
      focusManager.setFocused(undefined);
    }
    expect(dialog()).toBeInTheDocument();
  });

  it("An_unclear_Remove_says_so_and_offers_it_again_only_while_they_are_still_there", async () => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan));
    await list();
    app.crm.state.showroom.failing = [
      failure("DELETE", p.morgan, 502, "bad-gateway"),
      failure("DELETE", p.morgan, 500, "server-error", { afterCommit: true }),
    ];
    await user.click(button("Remove: Morgan Example"));
    await user.click(press("Remove"));
    expect(await within(dialog()).findByText("We could not tell whether the queue was changed.")).toBeInTheDocument();
    expect(press("Remove")).toBeInTheDocument();
    await noAxeViolations();
    await user.click(press("Remove"));
    await waitFor(() => {
      expect(within(dialog()).queryByRole("button", { name: "Remove" })).not.toBeInTheDocument();
    });
    expect(dialog()).toHaveTextContent("We could not tell whether the queue was changed.");
    expect(writes(app)).toHaveLength(2);
  });
});

describe("Showroom: Remove without the right to", () => {
  const forbidden = "You no longer have access to this.";
  const elsewhere = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", permissions: managerCodes });

  it.each<[string, (app: App) => void]>([
    // Refused 403: `/api/me` still says yes, so only the answer tells.
    ["the_answer_is_403", (app) => { app.crm.state.showroom.failing = [failure("DELETE", p.morgan, 403, "forbidden")]; }],
    // A manager still at another store: the server answers 404.
    ["it_went_at_this_store_only", (app) => { app.setStores([exampleStore, elsewhere]); }],
  ])("Only_Close_is_left_when_%s", async (_why, change) => {
    const user = userEvent.setup();
    const app = openAsManager(queueOf(p.riley, p.morgan), { stores: [manager, elsewhere] });
    // Bay Motors comes first by name.
    await user.selectOptions(await screen.findByRole("combobox", { name: "Store" }), exampleStore.name);
    await list();
    await user.click(button("Remove: Morgan Example"));
    change(app);
    const dialog = screen.getByRole("dialog");
    await user.click(within(dialog).getByRole("button", { name: "Remove" }));
    expect(await within(dialog).findByText(forbidden)).toBeInTheDocument();
    expect(within(dialog).queryByText(changed)).not.toBeInTheDocument();
    expect(within(dialog).getAllByRole("button").map((b) => b.textContent)).toEqual(["Close"]);
    expect(dialog.contains(document.activeElement)).toBe(true);
    await noAxeViolations();
    await user.click(within(dialog).getByRole("button", { name: "Close" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(document.body).not.toHaveFocus();
    expect(writes(app)).toHaveLength(1);
  });
});

describe("Showroom: another store", () => {
  const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", permissions: managerCodes });
  const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", permissions: managerCodes });
  const choose = (user: ReturnType<typeof userEvent.setup>, name: string) => user.selectOptions(screen.getByRole("combobox", { name: "Store" }), name);
  const open = () =>
    renderCrmArea("/crm/showroom", {
      stores: [harbor, bay],
      crm: { showroom: { queues: { [crmStoreIds.bay]: queueOf(p.riley, p.morgan), [crmStoreIds.harbor]: queueOf(p.avery) } } },
    });

  it("Switching_the_store_never_shows_the_first_store_s_rows", async () => {
    const user = userEvent.setup();
    const app = open();
    await list();
    expect(names()).toEqual(["Riley Example", "Morgan Example"]);
    const held = app.crm.hold("GET", `/api/showroom/${crmStoreIds.harbor}/up-queue`);
    await choose(user, "Harbor Motors");
    await held.arrived;
    expect(screen.getByText("Harbor Motors, 18 Dec 2026")).toBeInTheDocument();
    expect(screen.getByRole("status", { name: "Loading the up queue" })).toBeInTheDocument();
    expect(screen.queryByText(/Riley Example|Morgan Example/)).not.toBeInTheDocument();
    held.release();
    await list();
    expect(names()).toEqual(["Avery Fictional"]);
    expect(screen.getByRole("combobox", { name: "Store" })).toHaveFocus();
    await noAxeViolations();
  });

  it("A_store_change_drops_the_notice", async () => {
    const user = userEvent.setup();
    open();
    await list();
    await user.click(button("Move up: Morgan Example"));
    await waitFor(() => {
      expect(status()).toHaveTextContent("Morgan Example is now number 1 in the queue.");
    });
    await choose(user, "Harbor Motors");
    await waitFor(() => {
      expect(names()).toEqual(["Avery Fictional"]);
    });
    expect(status()).toBeEmptyDOMElement();
  });

  it("An_answer_goes_to_the_store_it_was_sent_for", async () => {
    const user = userEvent.setup();
    const app = open();
    await list();
    const held = app.crm.hold("POST", `/api/showroom/${crmStoreIds.bay}/up-queue/move`);
    await user.click(button("Move up: Morgan Example"));
    await held.arrived;
    await choose(user, "Harbor Motors");
    await waitFor(() => {
      expect(names()).toEqual(["Avery Fictional"]);
    });
    held.release();
    await appSettled();
    expect(names()).toEqual(["Avery Fictional"]);
    expect(status()).toBeEmptyDOMElement();
    // Back at Bay the change is there at once, before its re-read answers.
    const read = app.crm.hold("GET", `/api/showroom/${crmStoreIds.bay}/up-queue`);
    await choose(user, "Bay Motors");
    await read.arrived;
    expect(names()).toEqual(["Morgan Example", "Riley Example"]);
    read.release();
    await appSettled();
  });

  it("Going_away_and_back_during_a_change_does_not_allow_a_second_one", async () => {
    const user = userEvent.setup();
    const app = open();
    await list();
    const held = app.crm.hold("POST", `/api/showroom/${crmStoreIds.bay}/up-queue/move`);
    await user.click(button("Move up: Morgan Example"));
    await held.arrived;
    await choose(user, "Harbor Motors");
    await waitFor(() => {
      expect(names()).toEqual(["Avery Fictional"]);
    });
    // One store's change does not hold up the other's.
    expect(button("Join the queue")).not.toHaveAttribute("aria-disabled");
    await choose(user, "Bay Motors");
    await list();
    expect(button("Join the queue")).toHaveAttribute("aria-disabled", "true");
    await user.click(button("Join the queue"));
    expect(writes(app)).toHaveLength(1);
    held.release();
    await waitFor(() => {
      expect(names()).toEqual(["Morgan Example", "Riley Example"]);
    });
    await waitFor(() => {
      expect(button("Join the queue")).not.toHaveAttribute("aria-disabled");
    });
    await user.click(button("Join the queue"));
    await waitFor(() => {
      expect(names()).toEqual(["Morgan Example", "Riley Example", "Dana Example"]);
    });
    expect(writes(app)).toHaveLength(2);
  });
});
