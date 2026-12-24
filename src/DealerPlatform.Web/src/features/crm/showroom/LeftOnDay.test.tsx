import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ReadMeAgain } from "../../../test/ReadMeAgain";
import { renderCrmArea, type CrmAreaResult } from "../../../test/crmArea";
import { crmStore, crmStoreIds } from "../../../test/fixtures/crm";
import { showroomPeople as p, visitOf } from "../../../test/fixtures/crmShowroom";
import { failure, floorShown, gets, left, meReads, movingClock, noAxeViolations, openFloor, paths, rowOf, visitors } from "../../../test/crmShowroomPage";
import { appSettled } from "../../../test/settled";

/** "Left on {day}" (CRM showroom design 5.2): the visits that began on the chosen store day and have ended. All people are made up. */
const jordan = visitOf(1, { departedAt: "2026-12-18T14:50:00Z", outcome: "Left without buying" }); // 9:25 to 9:50 AM
const taylor = visitOf(2, { arrivedAt: "2026-12-18T14:30:00Z", departedAt: "2026-12-18T14:45:00Z", outcome: "Will come back", upType: "BeBack", salespersonId: p.morgan, salespersonName: "Morgan Example" });
const open = visitOf(3, { arrivedAt: "2026-12-18T14:40:00Z" });
// 11:50 PM on the 17th to 12:10 AM on the 18th.
const late = visitOf(4, { arrivedAt: "2026-12-18T04:50:00Z", departedAt: "2026-12-18T05:10:00Z", outcome: "Went to finance" });

const dayField = () => screen.getByLabelText<HTMLInputElement>("Day");
/** What a native date field reports for a whole date. */
const type = (value: string) => fireEvent.change(dayField(), { target: { value } });
const days = (app: CrmAreaResult, path = paths.board) => gets(app, path).map((r) => r.query?.["date"]);

afterEach(() => {
  vi.useRealTimers();
});

describe("Left on a day", () => {
  it("Only_ended_visits_newest_first_with_times_and_outcome", async () => {
    const app = openFloor([jordan, open, taylor, late]);
    await floorShown();
    expect(visitors(left())).toEqual(["Taylor Mock", "Jordan Sample"]);
    const row = rowOf(left(), "Taylor Mock");
    for (const text of ["Be-back", "With Morgan Example", "9:30 AM to 9:45 AM", "15 minutes", "Will come back"]) expect(within(row).getByText(text)).toBeInTheDocument();
    expect(within(left()).getByText("(2)")).toBeInTheDocument();
    expect(within(left()).getByText("Visits that began on this day and have ended.")).toBeInTheDocument();
    expect(within(left()).queryByRole("button", { name: /End visit/ })).not.toBeInTheDocument();
    expect(dayField()).toHaveValue("2026-12-18");
    expect(days(app)).toEqual(["2026-12-18"]);
    await noAxeViolations();
  });

  it("An_earlier_day_is_read_and_a_visit_that_left_after_midnight_shows_the_later_date", async () => {
    const app = openFloor([jordan, late]);
    await floorShown();
    const held = app.crm.hold("GET", paths.board);
    type("2026-12-17");
    await held.arrived;
    // Another day's rows are never under this one.
    expect(left("17 Dec 2026")).not.toHaveTextContent("Jordan Sample");
    held.release();
    await floorShown();
    expect(visitors(left("17 Dec 2026"))).toEqual(["Sam Placeholder"]);
    expect(left("17 Dec 2026")).toHaveTextContent("11:50 PM to 18 Dec 2026, 12:10 AM");
    expect(left("17 Dec 2026")).toHaveTextContent("20 minutes");
    expect(days(app)).toEqual(["2026-12-18", "2026-12-17"]);
    await noAxeViolations();
  });

  it("A_day_after_today_is_refused_and_nothing_is_requested", async () => {
    // 1:00 AM on the 19th at the store, still the 18th for the viewer: the store's day decides.
    const app = openFloor([], { now: () => new Date("2026-12-19T06:00:00Z"), viewerZone: "America/Los_Angeles", showroom: { clock: "2026-12-19T06:00:00Z" } });
    await floorShown();
    type("2026-12-20");
    await appSettled();
    expect(screen.getByText("Choose a day up to today.")).toBeInTheDocument();
    expect(dayField()).toHaveAttribute("aria-invalid", "true");
    expect(dayField()).toHaveValue("2026-12-20");
    // The list stays on the day it is for, and says so.
    expect(left("19 Dec 2026")).toBeInTheDocument();
    expect(days(app)).toEqual(["2026-12-19"]);
    await noAxeViolations();
    type("2026-12-18");
    await floorShown();
    expect(screen.queryByText("Choose a day up to today.")).not.toBeInTheDocument();
    expect(days(app)).toEqual(["2026-12-19", "2026-12-18"]);
    // From an earlier day too the list stays where it is.
    type("2027-01-02");
    await appSettled();
    expect(screen.getByText("Choose a day up to today.")).toBeInTheDocument();
    expect(left("18 Dec 2026")).toBeInTheDocument();
    expect(days(app)).toHaveLength(2);
  });

  it("Typing_a_year_requests_nothing_before_it_is_whole", async () => {
    const app = openFloor([]);
    await floorShown();
    for (const value of ["0002-12-17", "0020-12-17", "0202-12-17"]) type(value);
    await appSettled();
    expect(days(app)).toEqual(["2026-12-18"]);
    expect(dayField()).toHaveValue("0202-12-17");
    type("2026-12-17");
    await floorShown();
    expect(days(app)).toEqual(["2026-12-18", "2026-12-17"]);
    // Left unfinished, the field goes back to the day shown.
    type("");
    fireEvent.blur(dayField());
    expect(dayField()).toHaveValue("2026-12-17");
    expect(days(app)).toHaveLength(2);
  });

  it.each([
    ["Today_s_list_is_read_every_minute", "2026-12-18", 2],
    ["An_earlier_day_s_list_is_not", "2026-12-17", 0],
  ])("%s", async (_what, day, more) => {
    const clock = movingClock("2026-12-18T15:00:00Z");
    const app = openFloor([jordan, late], { now: clock.now });
    await floorShown();
    if (day !== "2026-12-18") type(day);
    await floorShown();
    const before = days(app).length;
    await clock.pass(60_500);
    await clock.pass(60_500);
    await appSettled();
    expect(days(app).slice(before)).toEqual(Array.from({ length: more }, () => day));
  });

  it("Ending_a_visit_of_the_earlier_day_on_screen_lists_it_there", async () => {
    const user = userEvent.setup();
    openFloor([visitOf(3, { arrivedAt: "2026-12-17T19:10:00Z" })]);
    await floorShown();
    type("2026-12-17");
    await floorShown();
    expect(visitors(left("17 Dec 2026"))).toEqual([]);
    await user.click(screen.getByRole("button", { name: "End visit: Drew Sample" }));
    await user.click(screen.getByRole("button", { name: "Sold" }));
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "End visit" }));
    await waitFor(() => {
      expect(visitors(left("17 Dec 2026"))).toEqual(["Drew Sample"]);
    });
  });

  it("A_409_no_time_zone_shows_the_message_and_reads_who_I_am_again", async () => {
    const app = openFloor([open], { showroom: { failing: [failure("GET", "/board", 409, "no-time-zone")] } });
    const before = meReads(app);
    const earlier = await screen.findByRole("region", { name: "Earlier visits" });
    expect(earlier).toHaveTextContent("so the list of earlier visits cannot be worked out.");
    expect(screen.getByRole("button", { name: "End visit: Drew Sample" })).toBeInTheDocument();
    await waitFor(() => {
      expect(meReads(app)).toBeGreaterThan(before);
    });
    await noAxeViolations();
    expect(gets(app, paths.board)).toHaveLength(1);
  });

  it("The_day_is_kept_on_return_in_memory_only_and_forgotten_for_someone_else", async () => {
    const user = userEvent.setup();
    const app = openFloor([jordan, late], { extra: <ReadMeAgain /> });
    await floorShown();
    type("2026-12-17");
    await floorShown();
    const menu = () => within(screen.getByRole("navigation", { name: "Main menu" }));
    const awayAndBack = async (between: () => Promise<void> = () => Promise.resolve()) => {
      await user.click(menu().getByRole("link", { name: "My day" }));
      await screen.findByRole("heading", { level: 1, name: "My day" });
      await between();
      await user.click(menu().getByRole("link", { name: "Showroom" }));
      await screen.findByRole("heading", { level: 1, name: "Showroom" });
      await floorShown();
    };
    await awayAndBack();
    expect(left("17 Dec 2026")).toBeInTheDocument();
    const storage = (s: Storage) => Array.from({ length: s.length }, (_, i) => `${s.key(i) ?? ""}=${s.getItem(s.key(i) ?? "") ?? ""}`).join("\n");
    const kept = [...app.locations, JSON.stringify(window.history.state), storage(sessionStorage), storage(localStorage)];
    expect(kept.filter((text) => /2026-12|Sample|Placeholder/.test(text))).toEqual([]);
    await awayAndBack(async () => {
      app.account.state.userId = "00000000-0000-4000-8000-0000000000b2";
      await user.click(screen.getByRole("button", { name: "Test: read who I am again" }));
      await appSettled();
    });
    expect(left("18 Dec 2026")).toBeInTheDocument();
    expect(dayField()).toHaveValue("2026-12-18");
  });

  it("Another_store_starts_at_its_own_today_and_never_shows_the_first_one_s_visits", async () => {
    const user = userEvent.setup();
    const [bay, harbor] = [crmStoreIds.bay, crmStoreIds.harbor];
    const app = renderCrmArea("/crm/showroom", {
      stores: [crmStore({ rooftopId: bay, name: "Bay Motors" }), crmStore({ rooftopId: harbor, name: "Harbor Motors" })],
      crm: { showroom: { visits: { [bay]: [late, open], [harbor]: [taylor] } } },
    });
    await floorShown();
    type("2026-12-17");
    await floorShown();
    expect(document.body).toHaveTextContent("Sam Placeholder");
    const held = app.crm.hold("GET", `/api/showroom/${harbor}/open-visits`);
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    await held.arrived;
    expect(document.body).not.toHaveTextContent(/Sam Placeholder|Drew Sample/);
    held.release();
    await floorShown();
    expect(visitors(left("18 Dec 2026"))).toEqual(["Taylor Mock"]);
    expect(days(app, `/api/showroom/${harbor}/board`)).toEqual(["2026-12-18"]);
    // One day is remembered, with its store: going back starts at today too, as on the dashboard.
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Bay Motors");
    await floorShown();
    expect(dayField()).toHaveValue("2026-12-18");
  });
});
