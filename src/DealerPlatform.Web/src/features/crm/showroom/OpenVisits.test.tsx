import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { crmStore, crmStoreIds, exampleStore } from "../../../test/fixtures/crm";
import { maxOpenVisits, queueOf, showroomPeople as p, visitOf } from "../../../test/fixtures/crmShowroom";
import { appSettled } from "../../../test/settled";
import { failure, floorShown, gets, here, hereHeading, left, meReads, movingClock, noAxeViolations, noZoneStore, openFloor, paths, returnToWindow, rowOf, rowsOf, visitors } from "../../../test/crmShowroomPage";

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
    expect(endButton("Taylor Mock")).toHaveFocus();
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
