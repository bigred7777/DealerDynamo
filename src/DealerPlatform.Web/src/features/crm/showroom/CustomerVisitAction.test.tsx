import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { ReadMeAgain } from "../../../test/ReadMeAgain";
import type { CrmAreaOptions, CrmAreaResult } from "../../../test/crmArea";
import { comeBack, failure, floorShown, meReads, movingClock, noAxeViolations, writes } from "../../../test/crmShowroomPage";
import { storageText } from "../../../test/crmTasks";
import { leadDetail, openLead, openWorkspace, workspaceCustomerId } from "../../../test/crmWorkspace";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { appointment, crmStore, crmStoreIds, exampleStore, salespersonCodes } from "../../../test/fixtures/crm";
import { queueOf, showroomPeople as p, visitOf, type BoardVisit, type ShowroomState } from "../../../test/fixtures/crmShowroom";
import { appSettled } from "../../../test/settled";

/**
 * "Log a showroom visit" on the customer page and the lead page (CRM showroom design 5.5), and the Log a walk-in dialog for a customer who
 * cannot be changed. The customer is Jordan Sample; 10:00 AM Eastern on 18 Dec 2026. All people are made up.
 */
const example = exampleStore;
const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
const start = "/api/showroom/visits";
const openPath = (store: string) => `/api/showroom/${store}/open-visits`;
const unclear = "We could not tell whether the walk-in was logged.";
const everyone = [
  { userId: p.morgan, displayName: "Morgan Example" },
  { userId: p.riley, displayName: "Riley Example" },
];
const jordanHere = (over: Partial<BoardVisit> = {}) => visitOf(1, { customerId: workspaceCustomerId, customerName: "Jordan Sample", ...over });
const lost = (status = 500) => failure("POST", start, status, "server-error", { afterCommit: true });

interface Options extends CrmAreaOptions {
  /** The store acted for: its visits, queue and people. */
  at?: string;
  visits?: BoardVisit[];
  failing?: ShowroomState["failing"];
  appointments?: ReturnType<typeof appointment>[];
}
type Page = "customer" | "lead";

/** The customer's page, or the page of their lead at `at`. */
async function openPage(page: Page, { at = example.rooftopId, visits = [], failing = [], appointments = [], ...rest }: Options = {}): Promise<CrmAreaResult> {
  const options = {
    extra: <ReadMeAgain />,
    ...rest,
    work: { appointments, people: { [at]: everyone } },
    crm: { showroom: { visits: { [at]: visits }, queues: { [at]: queueOf(p.morgan, p.riley) }, failing } },
  };
  const app = page === "customer" ? await openWorkspace(options) : await openLead({ ...options, lead: leadDetail({ rooftopId: at }), opportunities: [] });
  await appSettled();
  return app;
}

const user = () => userEvent.setup();
const button = () => screen.getByRole("button", { name: "Log a showroom visit" });
const noButton = () => {
  expect(screen.queryByRole("button", { name: "Log a showroom visit" })).not.toBeInTheDocument();
};
const link = () => screen.getByRole("link", { name: "In the showroom now" });
const noLink = () => {
  expect(screen.queryByRole("link", { name: "In the showroom now" })).not.toBeInTheDocument();
};
const h1 = () => screen.getByRole("heading", { level: 1 });
const dialog = () => screen.getByRole("dialog", { name: "Log a walk-in" });
const inside = () => within(dialog());
const press = (name: string) => inside().getByRole("button", { name });
const save = () => user().click(press("Log walk-in"));
const posts = (app: CrmAreaResult) => writes(app).filter((r) => r.path === start);
const reads = (app: CrmAreaResult, at = example.rooftopId) => app.crm.showroomRequests.filter((r) => r.path === openPath(at)).length;
const closed = () =>
  waitFor(() => {
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });
const open = async () => {
  await user().click(button());
  await appSettled();
};
const readMe = async () => {
  act(() => {
    screen.getByText("Test: read who I am again").click();
  });
  await appSettled();
};
const storeChoice = () => screen.getByRole("combobox", { name: "Store" });
const connected = () =>
  waitFor(() => {
    expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
  });

afterEach(() => {
  vi.useRealTimers();
});

const pages: Page[] = ["customer", "lead"];

describe("Log a showroom visit: who sees it", () => {
  it.each(pages.flatMap((page) => [["lead.read"], ["lead.write"], ["lead.read", "lead.write"]].map((codes) => ({ page, codes, name: `On_the_${page}_page_with_${codes.join("_and_")}` }))))(
    "$name",
    async ({ page, codes }) => {
      if (page === "lead" && !codes.includes("lead.read")) return; // The page itself is not found.
      const app = await openPage(page, { stores: [crmStore({ ...example, permissions: ["customer.read", ...codes] })], visits: [visitOf(2)] });
      if (codes.length === 2) {
        expect(button()).toBeInTheDocument();
        expect(reads(app)).toBe(1);
      } else {
        noButton();
        noLink();
        expect(app.crm.showroomRequests).toEqual([]);
      }
      await noAxeViolations();
    },
  );

  const readsOnly = ["customer.read", "lead.read"];
  it("On_a_lead_its_own_store_decides_never_the_selected_one", async () => {
    // Bay Motors is selected (first by name); the lead is at Example Motors.
    const app = await openPage("lead", { stores: [crmStore({ ...bay, permissions: readsOnly }), example] });
    expect(storeChoice()).toHaveValue(bay.rooftopId);
    await open();
    await save();
    await closed();
    expect(posts(app).map((r) => r.body)).toEqual([{ rooftopId: example.rooftopId, customerId: workspaceCustomerId, newCustomer: null, upType: "Fresh", salespersonId: null, clientKey: expect.any(String) as string }]);
    expect(reads(app, bay.rooftopId)).toBe(0);
  });

  it("On_a_lead_at_a_store_I_only_read_there_is_nothing_whatever_is_selected", async () => {
    const app = await openPage("lead", { stores: [bay, crmStore({ ...example, permissions: readsOnly })], visits: [jordanHere()] });
    expect(storeChoice()).toHaveValue(bay.rooftopId);
    noButton();
    noLink();
    expect(app.crm.showroomRequests).toEqual([]);
  });

  it("On_the_customer_page_the_selected_store_decides", async () => {
    const app = await openPage("customer", { stores: [bay, crmStore({ ...example, permissions: readsOnly })], at: bay.rooftopId, visits: [jordanHere()] });
    expect(link()).toBeInTheDocument();
    await user().selectOptions(storeChoice(), example.rooftopId);
    await appSettled();
    noLink();
    noButton();
    expect(reads(app, example.rooftopId)).toBe(0);
  });

  it("A_lead_reader_without_customer_read_can_log_the_visit", async () => {
    const app = await openPage("lead", { stores: [crmStore({ ...example, permissions: ["lead.read", "lead.write"] })] });
    await open();
    expect(dialog()).toHaveTextContent("Jordan Sample");
    await save();
    await closed();
    expect(posts(app)).toHaveLength(1);
  });
});

describe("Log a showroom visit: in the showroom now", () => {
  it.each(pages)("On_the_%s_page_it_links_to_the_showroom", async (page) => {
    const app = await openPage(page, { visits: [jordanHere()] });
    noButton();
    expect(link()).toHaveAttribute("href", "/crm/showroom");
    await noAxeViolations();
    await user().click(link());
    await floorShown();
    expect(app.location()).toBe("/crm/showroom");
    expect(screen.getByRole("heading", { level: 1, name: "Showroom" })).toHaveFocus();
  });

  it("On_a_lead_the_link_selects_the_lead_s_store_and_only_a_plain_press_does", async () => {
    await openPage("lead", { stores: [bay, example], visits: [jordanHere()] });
    expect(storeChoice()).toHaveValue(bay.rooftopId);
    const u = user();
    await u.keyboard("{Control>}");
    await u.click(link());
    await u.keyboard("{/Control}");
    expect(storeChoice()).toHaveValue(bay.rooftopId);
    await u.click(link());
    await floorShown();
    expect(storeChoice()).toHaveValue(example.rooftopId);
    expect(screen.getByRole("region", { name: "In the showroom now" })).toHaveTextContent("Jordan Sample");
    expect(screen.getByRole("heading", { level: 1, name: "Showroom" })).toHaveFocus();
  });

  it("A_visit_at_another_store_or_of_someone_else_does_not_count", async () => {
    const app = await openPage("customer", { stores: [bay, example], at: example.rooftopId, visits: [jordanHere()] });
    expect(button()).toBeInTheDocument();
    app.crm.state.showroom.visits[bay.rooftopId] = [visitOf(2)];
    await user().selectOptions(storeChoice(), example.rooftopId);
    await appSettled();
    expect(link()).toBeInTheDocument();
    await user().selectOptions(storeChoice(), bay.rooftopId);
    await appSettled();
    expect(button()).toBeInTheDocument();
  });

  it.each(pages)("On_the_%s_page_a_visit_left_open_on_an_earlier_day_does_not_count_and_the_return_is_logged", async (page) => {
    const app = await openPage(page, { visits: [jordanHere({ arrivedAt: "2026-12-17T15:00:00Z" })] });
    noLink();
    await open();
    await save();
    await closed();
    expect(await screen.findAllByText("Walk-in logged for Morgan Example. Their visit of 17 Dec 2026 was still open and has been ended.")).not.toHaveLength(0);
    expect(link()).toHaveFocus();
    expect(posts(app)).toHaveLength(1);
  });

  it("At_a_store_with_no_time_zone_a_visit_of_any_day_counts", async () => {
    await openPage("customer", { stores: [crmStore({ ...example, timeZone: "" })], visits: [jordanHere({ arrivedAt: "2026-12-10T15:00:00Z" })] });
    expect(link()).toBeInTheDocument();
  });

  it("It_is_read_once_and_on_coming_back_but_not_by_the_minute", async () => {
    const clock = movingClock("2026-12-18T15:00:00Z");
    const app = await openPage("customer", { now: clock.now });
    expect(reads(app)).toBe(1);
    await clock.pass(150_000);
    expect(reads(app)).toBe(1);
    comeBack();
    await appSettled();
    expect(reads(app)).toBe(2);
  });

  it("While_it_loads_and_when_it_fails_the_visit_can_be_logged", async () => {
    const app = await openPage("customer", { stores: [bay, example], at: example.rooftopId, visits: [jordanHere()], failing: [failure("GET", openPath(example.rooftopId), 503, "service-unavailable")] });
    const held = app.crm.hold("GET", openPath(example.rooftopId));
    await user().selectOptions(storeChoice(), example.rooftopId);
    await held.arrived;
    expect(button()).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    await appSettled();
    expect(button()).toBeInTheDocument();
    // The dialog reads for itself.
    await open();
    expect(inside().getByText(/^Riley Example has been with this customer since/)).toBeInTheDocument();
  });

  it("A_refusal_reads_who_I_am_once", async () => {
    const app = await openPage("customer", { failing: [failure("GET", openPath(example.rooftopId), 404, "not-found", { times: 3 })] });
    const before = meReads(app);
    comeBack();
    await appSettled();
    expect(meReads(app)).toBe(before);
    expect(before).toBe(2);
  });

  it("It_follows_visits_elsewhere_and_keeps_the_focus", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const app = await openPage("customer");
    await connected();
    const pushed = async (type: string) => {
      act(() => {
        fakeRealtime().emitCrm("notify", type, { rooftopId: example.rooftopId, visitId: jordanHere().id, salespersonId: p.riley });
      });
      await act(async () => {
        await vi.advanceTimersByTimeAsync(5000);
      });
      await appSettled();
    };
    act(() => {
      button().focus();
    });
    app.crm.state.showroom.visits[example.rooftopId] = [jordanHere()];
    await pushed("crm.showroom.visit_started");
    expect(link()).toHaveFocus();
    app.crm.state.showroom.visits[example.rooftopId] = [];
    await pushed("crm.showroom.visit_ended");
    expect(button()).toHaveFocus();
    // Focus elsewhere is left alone.
    h1().focus();
    app.crm.state.showroom.visits[example.rooftopId] = [jordanHere()];
    await pushed("crm.showroom.visit_started");
    expect(link()).toBeInTheDocument();
    expect(h1()).toHaveFocus();
  });

  it("The_window_losing_focus_does_not_lose_the_control_s", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const app = await openPage("customer");
    await connected();
    act(() => {
      button().focus();
      // As a browser does: the control is blurred and stays the page's active element.
      fireEvent.blur(button());
    });
    expect(button()).toHaveFocus();
    app.crm.state.showroom.visits[example.rooftopId] = [jordanHere()];
    act(() => {
      fakeRealtime().emitCrm("notify", "crm.showroom.visit_started", { rooftopId: example.rooftopId, visitId: jordanHere().id, salespersonId: p.riley });
    });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5000);
    });
    await appSettled();
    expect(link()).toHaveFocus();
  });

  it("When_the_right_goes_the_focus_goes_to_the_heading", async () => {
    const app = await openPage("customer");
    act(() => {
      button().focus();
    });
    app.setStores([crmStore({ ...example, permissions: ["customer.read", "lead.read"] })]);
    await readMe();
    noButton();
    expect(h1()).toHaveFocus();
  });
});

describe("Log a showroom visit: the dialog on these pages", () => {
  it.each(pages)("On_the_%s_page_the_dialog_outlives_a_re_read_and_a_lost_right", async (page) => {
    const app = await openPage(page);
    await open();
    await user().click(inside().getByRole("radio", { name: "Be-back" }));
    // The control behind it becomes the link; the dialog says so and stays.
    app.crm.state.showroom.visits[example.rooftopId] = [jordanHere()];
    comeBack();
    await appSettled();
    expect(inside().getByText(/^Riley Example has been with this customer since/)).toBeInTheDocument();
    expect(inside().queryByRole("radio")).not.toBeInTheDocument();
    app.setStores([crmStore({ ...example, permissions: salespersonCodes.filter((code) => code !== "lead.write") })]);
    await readMe();
    expect(inside().getByText("You no longer have access to this.")).toBeInTheDocument();
    await noAxeViolations();
    await user().click(press("Close"));
    await closed();
    noButton();
    expect(h1()).toHaveFocus();
  });

  it("On_a_lead_the_dialog_stays_and_says_so_when_the_store_goes", async () => {
    const app = await openPage("lead", { stores: [bay, example] });
    await open();
    app.account.state.stores = [bay];
    await readMe();
    expect(inside().getByText("You no longer have access to this.")).toBeInTheDocument();
  });

  it("On_the_customer_page_another_store_closes_it_and_it_does_not_come_back", async () => {
    const app = await openPage("customer", { stores: [bay, example], at: bay.rooftopId });
    await open();
    app.setStores([example]);
    await readMe();
    await closed();
    app.setStores([bay, example]);
    await readMe();
    await user().selectOptions(storeChoice(), bay.rooftopId);
    await appSettled();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(button()).toBeInTheDocument();
  });

  it.each(pages)("On_the_%s_page_a_saved_visit_is_said_and_focus_is_on_the_link", async (page) => {
    const app = await openPage(page);
    await open();
    await save();
    await closed();
    expect(await screen.findAllByText("Walk-in logged for Morgan Example.")).not.toHaveLength(0);
    expect(link()).toHaveFocus();
    expect(posts(app)).toHaveLength(1);
    await noAxeViolations();
  });

  it("Saved_with_the_list_unread_it_still_says_here_until_a_newer_read", async () => {
    const app = await openPage("customer");
    await open();
    const held = app.crm.hold("POST", start);
    await save();
    await held.arrived;
    app.crm.state.showroom.failing = [failure("GET", "/open-visits", 503, "service-unavailable")];
    held.release();
    await closed();
    expect(await screen.findAllByText("Walk-in logged.")).not.toHaveLength(0);
    expect(link()).toHaveFocus();
    app.crm.state.showroom.visits[example.rooftopId] = [];
    comeBack();
    await appSettled();
    expect(button()).toBeInTheDocument();
  });

  it("Saved_with_the_list_unread_it_says_so_for_that_store_only", async () => {
    const app = await openPage("customer", { stores: [bay, example], at: bay.rooftopId });
    await open();
    const held = app.crm.hold("POST", start);
    await save();
    await held.arrived;
    app.crm.state.showroom.failing = [failure("GET", "/open-visits", 503, "service-unavailable", { times: 2 })];
    held.release();
    await closed();
    expect(link()).toBeInTheDocument();
    // The other store's list cannot be read either: nothing says they are there.
    await user().selectOptions(storeChoice(), example.rooftopId);
    await appSettled();
    expect(button()).toBeInTheDocument();
    noLink();
  });

  it("Cancel_changes_nothing_and_returns_to_the_button", async () => {
    const app = await openPage("customer");
    await open();
    await user().click(press("Cancel"));
    await closed();
    expect(button()).toHaveFocus();
    expect(posts(app)).toEqual([]);
  });

  it.each(pages)("On_the_%s_page_Show_the_visit_opens_the_showroom_of_that_store", async (page) => {
    const at = page === "lead" ? example : bay;
    const app = await openPage(page, { stores: [bay, example], at: at.rooftopId, failing: [failure("GET", openPath(at.rooftopId), 503, "service-unavailable")], visits: [jordanHere()] });
    await open();
    await user().click(press("Show the visit"));
    await closed();
    await floorShown();
    expect(app.location()).toBe("/crm/showroom");
    expect(storeChoice()).toHaveValue(at.rooftopId);
    expect(screen.getByRole("region", { name: "In the showroom now" })).toHaveTextContent("Jordan Sample");
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1, name: "Showroom" })).toHaveFocus();
    });
  });

  it("Nothing_of_the_customer_reaches_the_address_history_storage_or_console", async () => {
    const logged = (["log", "info", "warn", "error", "debug"] as const).map((level) => vi.spyOn(console, level));
    const app = await openPage("lead", { stores: [bay, example] });
    await open();
    await save();
    await closed();
    await user().click(link());
    await floorShown();
    const kept = [...app.locations, window.location.href, JSON.stringify(window.history.state), storageText(sessionStorage), storageText(localStorage), JSON.stringify(logged.map((spy) => spy.mock.calls))];
    expect(kept.filter((text) => /Jordan|Sample|010-?0001|customer1@/.test(text) || text.includes(workspaceCustomerId))).toEqual([]);
    for (const spy of logged) spy.mockRestore();
  });
});

describe("Log a walk-in for a customer who is given", () => {
  it("Names_them_and_offers_no_search_and_no_new_customer", async () => {
    await openPage("customer");
    await open();
    expect(inside().getByText("Customer")).toBeInTheDocument();
    expect(inside().getByText("Jordan Sample")).toBeInTheDocument();
    expect(inside().queryByRole("searchbox")).not.toBeInTheDocument();
    for (const name of ["Find a customer", "New customer"]) expect(inside().queryByRole("radio", { name })).not.toBeInTheDocument();
    expect(inside().queryByRole("button", { name: "Choose another customer" })).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("Their_appointment_is_checked_at_once_and_preselects", async () => {
    const app = await openPage("lead", {
      appointments: [appointment(1, { customerId: workspaceCustomerId, scheduledStart: "2026-12-18T19:00:00Z", scheduledEnd: "2026-12-18T20:00:00Z", userId: p.riley, userDisplayName: "Riley Example" })],
    });
    await open();
    expect(inside().getByText("Jordan Sample has an appointment today at 2:00 PM with Riley Example.")).toBeInTheDocument();
    expect(inside().getByRole("radio", { name: "Appointment" })).toBeChecked();
    await noAxeViolations();
    await save();
    await closed();
    expect(posts(app)[0]?.body).toMatchObject({ upType: "Appointment", salespersonId: p.riley });
  });

  it("Unclear_and_sent_again_it_is_one_visit", async () => {
    const app = await openPage("customer", { failing: [lost()] });
    await open();
    await save();
    expect(await inside().findByText(unclear)).toBeInTheDocument();
    await noAxeViolations();
    await save();
    await closed();
    expect(link()).toHaveFocus();
    expect(posts(app)).toHaveLength(2);
    expect(app.crm.state.showroom.visits[example.rooftopId]).toHaveLength(1);
  });

  // Final review B, m1: the visit there was has ended, so the page does not say that they are here.
  it("Sent_again_after_that_visit_has_ended_they_are_not_said_to_be_here", async () => {
    const app = await openPage("customer", { failing: [lost()] });
    await open();
    await save();
    await inside().findByText(unclear);
    const visits = app.crm.state.showroom.visits[example.rooftopId] ?? [];
    app.crm.state.showroom.visits[example.rooftopId] = visits.map((v) => ({ ...v, departedAt: "2026-12-18T15:00:00Z", outcome: "Sold" }));
    await save();
    await closed();
    expect(await screen.findAllByText("This walk-in was logged earlier, and that visit has since ended. If the customer is here, log a new walk-in.")).not.toHaveLength(0);
    expect(button()).toHaveFocus();
    noLink();
  });

  it.each(pages)("On_the_%s_page_somebody_who_is_here_stops_it_and_can_be_taken", async (page) => {
    const app = await openPage(page);
    await open();
    app.crm.state.showroom.visits[example.rooftopId] = [jordanHere()];
    await save();
    expect(await inside().findByText("Riley Example has been with this customer since 9:25 AM.")).toBeInTheDocument();
    expect(press("Tell Riley Example the customer is waiting")).toBeInTheDocument();
    expect(inside().queryByRole("button", { name: "Log walk-in" })).not.toBeInTheDocument();
    await noAxeViolations();
    await user().click(press("Take this customer myself"));
    await closed();
    expect(await screen.findAllByText("Jordan Sample's visit is now with Dana Example.")).not.toHaveLength(0);
    expect(link()).toHaveFocus();
    expect(posts(app)).toHaveLength(1);
  });

  it("A_customer_who_is_gone_is_said_and_nothing_more_can_be_sent", async () => {
    const app = await openPage("customer");
    await open();
    app.crm.state.customers.customers = [];
    await save();
    expect(await inside().findByText("The walk-in was not logged.")).toBeInTheDocument();
    expect(inside().getByText("This customer is no longer in DealerDynamo.")).toBeInTheDocument();
    expect(inside().queryByText(/Choose another/)).not.toBeInTheDocument();
    expect(inside().queryByRole("button", { name: "Log walk-in" })).not.toBeInTheDocument();
    expect(dialog().contains(document.activeElement)).toBe(true);
    await noAxeViolations();
    expect(posts(app)).toHaveLength(1);
  });

  it("Two_presses_send_one", async () => {
    const app = await openPage("customer");
    await open();
    const held = app.crm.hold("POST", start);
    await user().dblClick(press("Log walk-in"));
    await held.arrived;
    await save();
    held.release();
    await closed();
    expect(posts(app)).toHaveLength(1);
  });

  it("Leaving_the_page_during_the_save_the_answer_is_still_said", async () => {
    const app = await openPage("customer");
    await connected();
    await open();
    const held = app.crm.hold("POST", start);
    await save();
    await held.arrived;
    act(() => {
      fakeRealtime().emitCrm("assigned", "crm.showroom.visit_started", { visitId: visitOf(9).id, rooftopId: example.rooftopId, salespersonId: p.me, actorUserId: p.avery });
    });
    await userEvent.setup({ pointerEventsCheck: 0 }).click(screen.getByRole("link", { name: "Open the showroom", hidden: true }));
    await closed();
    held.release();
    expect(await screen.findAllByText("Example Motors: Walk-in logged for Morgan Example.")).not.toHaveLength(0);
  });
});
