import { focusManager } from "@tanstack/react-query";
import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaOptions } from "../../../test/crmArea";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { crmStore, crmStoreIds, exampleStore, managerCodes } from "../../../test/fixtures/crm";
import { dashboard, emptyDashboard, type CrmDashboard } from "../../../test/fixtures/crmDashboard";
import { ReadMeAgain } from "../../../test/ReadMeAgain";
import { appSettled } from "../../../test/settled";

/**
 * The Store dashboard (design 5.2 screen 10, `/crm/dashboard`): a manager's view of the selected store over store days, every figure
 * from the server with its definition, a rate with nothing to divide said in words, the two tables, and the states. The clock reads
 * 10:00 AM Eastern on 18 Dec 2026. Every value is made up.
 */
type App = ReturnType<typeof renderCrmArea>;

const manager = crmStore({ ...exampleStore, roles: ["SalesManager"], permissions: managerCodes });
const storeId = exampleStore.rooftopId;
const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", roles: ["SalesManager"], permissions: managerCodes });
const bayPacific = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", roles: ["SalesManager"], permissions: managerCodes, timeZone: "America/Los_Angeles" });
const office = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read", "customer.write", "report.read"] });
const noZone = crmStore({ ...manager, timeZone: "" });

function openDashboard(options: CrmAreaOptions & { figures?: CrmDashboard } = {}): App {
  const { figures, ...rest } = options;
  return renderCrmArea("/crm/dashboard", {
    stores: [manager],
    ...rest,
    crm: { dashboard: { [storeId]: figures ?? dashboard() }, ...rest.crm },
  });
}

async function figuresShown() {
  expect(await screen.findByRole("heading", { level: 2, name: "Leads and responses" })).toBeInTheDocument();
}

/** A figure's card: its name, value, count line, bar and definition. */
const figure = (name: string) => {
  const term = screen.getAllByRole("term").find((t) => t.textContent === name);
  if (term === undefined) throw new Error(`No figure named ${name}`);
  return term.parentElement as HTMLElement;
};
const statusLine = () => screen.getByTestId("dashboard-status");
const form = () => screen.getByRole("form", { name: "Days to show" });
const quick = (name: string) => within(screen.getByRole("group", { name: "Quick choices" })).getByRole("button", { name });
const fromField = () => within(form()).getByLabelText(/^From/);
const toField = () => within(form()).getByLabelText(/^To/);
const cellsOf = (table: HTMLElement) =>
  within(table)
    .getAllByRole("row")
    .slice(1)
    .map((row) => [...row.querySelectorAll("th, td")].map((c) => c.textContent));
const meReads = (app: App) => app.account.requests.filter((r) => r.path === "/api/me").length;

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

describe("DashboardPage", () => {
  it("Loading_says_so_and_reads_the_store_s_month_to_date", async () => {
    const app = openDashboard();
    const held = app.crm.hold("GET", "/api/crm/dashboard");
    await screen.findByRole("heading", { level: 1, name: "Dashboard" });
    await held.arrived;
    expect(screen.getByRole("status", { name: "Loading the dashboard" })).toBeInTheDocument();
    expect(app.crm.dashboardReads()).toEqual([{ rooftopId: storeId, from: "2026-12-01", to: "2026-12-18" }]);
    // The read is held, so the app is not settled: axe the loading state as it is.
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    await figuresShown();
  });

  it("Figures_and_both_tables_with_their_definitions", async () => {
    openDashboard();
    await figuresShown();
    expect(screen.getByText("Example Motors, 1 Dec 2026 to 18 Dec 2026")).toBeInTheDocument();
    // m4: the time of the read is in the polite status line, so each new read is announced.
    expect(statusLine()).toHaveTextContent("Showing 1 Dec 2026 to 18 Dec 2026. Figures as of 10:00 AM.");

    expect(figure("Leads")).toHaveTextContent("38");
    expect(figure("Leads")).toHaveTextContent("New leads received in these days. Duplicates are not counted here.");
    expect(figure("Duplicates")).toHaveTextContent("3");
    expect(figure("First response, median")).toHaveTextContent("12.5 minutes");
    expect(figure("First response, median")).toHaveTextContent("from its release if it was held");
    expect(figure("First response, average")).toHaveTextContent("41.2 minutes");
    expect(figure("Within the response time")).toHaveTextContent("86.7%");
    expect(figure("Within the response time")).toHaveTextContent("of 30 answered");
    expect(figure("Within the response time")).toHaveTextContent("The target as it is set today is used for every lead.");
    const within30 = within(figure("Within the response time")).getByRole("progressbar", { name: "Within the response time" });
    expect(within30).toHaveAttribute("value", "86.7");
    expect(within30).toHaveAttribute("aria-valuetext", "86.7%, of 30 answered");
    // m2: beside the bar only the counts are shown; the large value is not heard a second time (the bar says it all).
    expect(within(figure("Within the response time")).getByText("of 30 answered")).toBeVisible();
    expect(within(figure("Within the response time")).queryByText("86.7%, of 30 answered")).not.toBeInTheDocument();
    expect(within(figure("Within the response time")).getByText("86.7%")).toHaveAttribute("aria-hidden", "true");
    expect(within(figure("Show rate")).getByText("18 of 28 showed")).toBeVisible();
    expect(within(figure("Show rate")).getByRole("progressbar")).toHaveAttribute("aria-valuetext", "64.3%, 18 of 28 showed");
    // A figure with no bar keeps its value for everyone.
    expect(within(figure("Close rate")).getByText("23.7%")).not.toHaveAttribute("aria-hidden");
    expect(figure("No response")).toHaveTextContent("8");
    expect(figure("Appointments set")).toHaveTextContent("28");
    expect(figure("Appointments set")).toHaveTextContent("Cancelled ones are counted too.");
    expect(figure("Showed")).toHaveTextContent("18");
    expect(figure("Show rate")).toHaveTextContent("64.3%");
    expect(figure("Show rate")).toHaveTextContent("18 of 28 showed");
    expect(within(figure("Show rate")).getByRole("progressbar", { name: "Show rate" })).toHaveAttribute("value", "64.3");
    expect(figure("Sold")).toHaveTextContent("9");
    expect(figure("Lost")).toHaveTextContent("4");
    expect(figure("Lost")).toHaveTextContent("without closing its opportunity is not counted");
    expect(figure("Close rate")).toHaveTextContent("23.7%");
    expect(figure("Close rate")).toHaveTextContent("9 sold, 38 received");
    expect(figure("Close rate")).toHaveTextContent("so this can be above 100%");
    // A rate that can pass 100% has no bar.
    expect(within(figure("Close rate")).queryByRole("progressbar")).not.toBeInTheDocument();
    expect(screen.getAllByRole("progressbar")).toHaveLength(2);

    const sources = screen.getByRole("table", { name: "Leads by source at Example Motors" });
    expect(within(sources).getAllByRole("columnheader").map((h) => h.textContent)).toEqual(["Source", "Leads", "Sold"]);
    expect(cellsOf(sources)).toEqual([
      ["Example Cars Online", "17", "4"],
      ["Walk-in", "9", "3"],
      ["Dealer website", "8", "2"],
      ["Phone", "4", "0"],
    ]);
    // I3: the note says what the query does: a source is listed for a lead that was not a duplicate.
    expect(
      screen.getByText(
        "Sold here counts sales from leads that came from the source; a source is listed when it had a lead in these days that was not a duplicate. Sales from earlier leads of any other source, and sales with no lead, are counted in Sold above only.",
      ),
    ).toBeInTheDocument();
    const people = screen.getByRole("table", { name: "Figures by person at Example Motors" });
    expect(screen.getByRole("heading", { level: 2, name: "By person" })).toBeInTheDocument();
    expect(within(people).getAllByRole("columnheader").map((h) => h.textContent)).toEqual(["Person", "Leads", "Calls", "Emails", "Texts", "Appointments set", "Sold"]);
    expect(cellsOf(people)).toEqual([
      ["Morgan Example", "14", "31", "22", "18", "9", "4"],
      ["Riley Example", "12", "25", "17", "20", "8", "3"],
      ["Avery Fictional", "7", "12", "9", "6", "6", "2"],
      ["Name unavailable", "0", "3", "0", "1", "0", "0"],
      ["Name unavailable", "0", "0", "0", "0", "1", "0"],
    ]);
    expect(screen.getByText(/the rows need not add up to them\.$/)).toBeInTheDocument();
    // No id, and no totals row the server did not send.
    expect(document.body.textContent).not.toMatch(/00000000-/);
    expect(screen.queryByText(/^Total/)).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("No_leads_in_the_days_says_so_and_never_0_percent", async () => {
    openDashboard({ figures: emptyDashboard() });
    await figuresShown();
    expect(figure("Close rate")).toHaveTextContent("No leads in these days");
    expect(figure("Show rate")).toHaveTextContent("No appointments set");
    expect(figure("Within the response time")).toHaveTextContent("No responses yet");
    expect(figure("First response, median")).toHaveTextContent("No responses yet");
    expect(figure("First response, average")).toHaveTextContent("No responses yet");
    expect(figure("Leads")).toHaveTextContent("0");
    // No figure reads as a percentage (the definitions may still say "100%").
    expect(screen.getAllByRole("definition").filter((dd) => /^\d+(\.\d)?%$/.test(dd.textContent))).toEqual([]);
    expect(screen.queryByRole("progressbar")).not.toBeInTheDocument();
    expect(screen.getByText("No leads in these days.")).toBeInTheDocument();
    expect(screen.getByText("Nobody has leads, contacts, appointments or sales in these days.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("Leads_nobody_answered_yet_have_no_response_rate_but_a_close_rate", async () => {
    openDashboard({ figures: emptyDashboard({ leads: 5, firstResponse: { medianMinutes: null, averageMinutes: null, withinSlaPercent: 0, noResponse: 5 } }) });
    await figuresShown();
    expect(figure("Within the response time")).toHaveTextContent("No responses yet");
    expect(figure("No response")).toHaveTextContent("5");
    expect(figure("Close rate")).toHaveTextContent("0%");
    expect(figure("Close rate")).toHaveTextContent("0 sold, 5 received");
  });

  it("Long_response_times_say_hours_too", async () => {
    openDashboard({ figures: dashboard({ firstResponse: { medianMinutes: 90, averageMinutes: 1250.5, withinSlaPercent: 10, noResponse: 0 } }) });
    await figuresShown();
    expect(figure("First response, median")).toHaveTextContent("90 minutes (about 1.5 hours)");
    expect(figure("First response, average")).toHaveTextContent("1,250.5 minutes (about 20.8 hours)");
  });

  it("The_default_days_are_the_store_s_month_on_its_own_clock", async () => {
    // 1:30 AM on 1 Jan 2027 in Eastern Time, the store's; still 10:30 PM on 31 Dec 2026 for the viewer in Pacific Time.
    const app = openDashboard({ now: () => new Date("2027-01-01T06:30:00Z"), viewerZone: "America/Los_Angeles" });
    await figuresShown();
    expect(app.crm.dashboardReads()).toEqual([{ rooftopId: storeId, from: "2027-01-01", to: "2027-01-01" }]);
    expect(screen.getByText("Times are in Eastern Time, the store's time zone.")).toBeInTheDocument();
    expect(statusLine()).toHaveTextContent("Showing 1 Jan 2027. Figures as of 1:30 AM.");
  });

  it("Quick_choices_apply_at_once_and_say_which_is_shown", async () => {
    const user = userEvent.setup();
    const app = openDashboard();
    await figuresShown();
    expect(quick("Month to date")).toHaveAttribute("aria-pressed", "true");
    await user.click(quick("Last 7 days"));
    await waitFor(() => {
      expect(app.crm.dashboardReads().at(-1)).toEqual({ rooftopId: storeId, from: "2026-12-12", to: "2026-12-18" });
    });
    expect(quick("Last 7 days")).toHaveAttribute("aria-pressed", "true");
    expect(quick("Month to date")).toHaveAttribute("aria-pressed", "false");
    expect(fromField()).toHaveValue("2026-12-12");
    await user.click(quick("Last month"));
    await waitFor(() => {
      expect(app.crm.dashboardReads().at(-1)).toMatchObject({ from: "2026-11-01", to: "2026-11-30" });
    });
    await user.click(quick("Today"));
    await waitFor(() => {
      expect(statusLine()).toHaveTextContent("Showing 18 Dec 2026.");
    });
    expect(app.crm.dashboardReads().at(-1)).toMatchObject({ from: "2026-12-18", to: "2026-12-18" });
    await noAxeViolations();
  });

  it("Days_typed_are_checked_before_any_request", async () => {
    const user = userEvent.setup();
    const app = openDashboard();
    await figuresShown();
    const reads = () => app.crm.dashboardReads().length;
    const before = reads();
    const show = within(form()).getByRole("button", { name: "Show" });

    fireEvent.change(fromField(), { target: { value: "2025-12-17" } });
    await user.click(show);
    expect(await within(form()).findByText("Choose at most 366 days.")).toBeInTheDocument();
    expect(toField()).toHaveFocus();
    expect(toField()).toHaveAttribute("aria-invalid", "true");
    await noAxeViolations();

    fireEvent.change(fromField(), { target: { value: "2026-12-10" } });
    fireEvent.change(toField(), { target: { value: "2026-12-09" } });
    await user.click(show);
    expect(await within(form()).findByText("The first day must be on or before the last day.")).toBeInTheDocument();

    fireEvent.change(toField(), { target: { value: "2026-12-19" } });
    await user.click(show);
    expect(await within(form()).findByText("Choose a day up to today.")).toBeInTheDocument();

    fireEvent.change(fromField(), { target: { value: "" } });
    await user.click(show);
    expect(await within(form()).findByText("Choose a day.")).toBeInTheDocument();
    expect(fromField()).toHaveFocus();
    expect(reads()).toBe(before);

    fireEvent.change(fromField(), { target: { value: "2025-12-18" } });
    fireEvent.change(toField(), { target: { value: "2026-12-18" } });
    await user.click(show);
    await waitFor(() => {
      expect(app.crm.dashboardReads().at(-1)).toEqual({ rooftopId: storeId, from: "2025-12-18", to: "2026-12-18" });
    });
    expect(within(form()).queryByText("Choose at most 366 days.")).not.toBeInTheDocument();
    expect(await screen.findByText("Showing 18 Dec 2025 to 18 Dec 2026. Figures as of 10:00 AM.")).toBeInTheDocument();
  });

  it("A_store_with_no_time_zone_says_so_and_reads_nothing", async () => {
    const app = openDashboard({ stores: [noZone] });
    await screen.findByRole("heading", { level: 1, name: "Dashboard" });
    expect(
      await screen.findByText("This store has no time zone set, so the dashboard cannot work out its days. DealerDynamo sets it: contact DealerDynamo support."),
    ).toBeInTheDocument();
    expect(screen.queryByRole("form", { name: "Days to show" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Refresh" })).not.toBeInTheDocument();
    // m3: the page shows no times, so the header does not say whose time zone they are in.
    expect(screen.queryByText(/Times are in/)).not.toBeInTheDocument();
    await noAxeViolations();
    expect(app.crm.dashboardReads()).toEqual([]);
  });

  // m1: a failed read has no data, so it would always count as stale: returning to the window must not run the heavy read again.
  it.each([
    [500, "server-error"],
    [503, "service-unavailable"],
  ])("After_a_%i_returning_to_the_window_reads_nothing_more", async (status, slug) => {
    const app = openDashboard({ crm: { dashboardFailing: { status, slug, title: "Refused.", times: 1 } } });
    await screen.findByRole("button", { name: "Try again" });
    expect(app.crm.dashboardReads()).toHaveLength(1);
    try {
      for (let i = 0; i < 3; i += 1) {
        act(() => {
          focusManager.setFocused(false);
          focusManager.setFocused(true);
        });
      }
      await appSettled();
      expect(app.crm.dashboardReads()).toHaveLength(1);
    } finally {
      focusManager.setFocused(undefined);
    }
  });

  it("Returning_to_the_window_after_five_minutes_reads_figures_again", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const app = openDashboard();
      await figuresShown();
      await act(async () => {
        await vi.advanceTimersByTimeAsync(5 * 60_000 + 1000);
      });
      act(() => {
        focusManager.setFocused(false);
        focusManager.setFocused(true);
      });
      await waitFor(() => {
        expect(app.crm.dashboardReads()).toHaveLength(2);
      });
    } finally {
      focusManager.setFocused(undefined);
      vi.useRealTimers();
    }
  });

  // m5: a 403 is a refusal that may mean the person lost report.read here: who they are is read again once.
  it("A_403_reads_who_I_am_again_once", async () => {
    const app = openDashboard({ crm: { dashboardFailing: { status: 403, slug: "forbidden", title: "Forbidden.", times: 1 } } });
    await screen.findByRole("heading", { name: "The dashboard could not be loaded" });
    await waitFor(() => {
      expect(meReads(app)).toBe(2);
    });
    await appSettled();
    expect(meReads(app)).toBe(2);
  });

  // m4: Refresh empties the polite status line while it reads, then says the days and the new time; focus stays on Refresh.
  it("Refresh_is_announced_in_the_status_line_and_focus_stays", async () => {
    const user = userEvent.setup();
    const app = openDashboard();
    await figuresShown();
    const refresh = screen.getByRole("button", { name: "Refresh" });
    const held = app.crm.hold("GET", "/api/crm/dashboard");
    await user.click(refresh);
    await held.arrived;
    expect(statusLine()).toHaveTextContent(/^$/);
    held.release();
    await waitFor(() => {
      expect(statusLine()).toHaveTextContent("Showing 1 Dec 2026 to 18 Dec 2026. Figures as of 10:00 AM.");
    });
    expect(refresh).toHaveFocus();
  });

  it("The_status_line_keeps_its_height_while_a_Refresh_runs_and_takes_none_before_the_first_answer", async () => {
    // Task 17 review m4: the stylesheet takes an empty line out of the flow only without data-holds-height, so the figures do not move.
    const user = userEvent.setup();
    const app = openDashboard();
    const first = app.crm.hold("GET", "/api/crm/dashboard");
    await first.arrived;
    expect(statusLine()).toHaveTextContent(/^$/);
    expect(statusLine()).not.toHaveAttribute("data-holds-height");
    first.release();
    await figuresShown();
    expect(statusLine()).toHaveAttribute("data-holds-height");
    const held = app.crm.hold("GET", "/api/crm/dashboard");
    await user.click(screen.getByRole("button", { name: "Refresh" }));
    await held.arrived;
    expect(statusLine()).toHaveTextContent(/^$/);
    expect(statusLine()).toHaveAttribute("data-holds-height");
    held.release();
    await waitFor(() => {
      expect(statusLine()).not.toHaveTextContent(/^$/);
    });
    expect(statusLine()).toHaveAttribute("data-holds-height");
  });

  it("A_500_reads_who_I_am_again_once_and_says_it_failed_with_no_retry", async () => {
    const user = userEvent.setup();
    const app = openDashboard({ crm: { dashboardFailing: { status: 500, slug: "server-error", title: "An unexpected error occurred.", times: 1 } } });
    expect(await screen.findByRole("heading", { name: "The dashboard could not be loaded" })).toBeInTheDocument();
    await waitFor(() => {
      expect(meReads(app)).toBe(2);
    });
    expect(app.crm.dashboardReads()).toHaveLength(1);
    await noAxeViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    await figuresShown();
    expect(meReads(app)).toBe(2);
  });

  it("A_500_after_the_store_lost_its_time_zone_says_so", async () => {
    const app = openDashboard({ crm: { dashboardFailing: { status: 500, slug: "server-error", title: "An unexpected error occurred.", times: 1 } } });
    const held = app.crm.hold("GET", "/api/crm/dashboard");
    await held.arrived;
    app.setStores([noZone]);
    held.release();
    expect(await screen.findByText(/^This store has no time zone set, so the dashboard cannot work out its days\./)).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "The dashboard could not be loaded" })).not.toBeInTheDocument();
    expect(app.crm.dashboardReads()).toHaveLength(1);
  });

  it("The_key_outage_says_try_again_in_a_few_minutes_with_no_retry", async () => {
    const user = userEvent.setup();
    const app = openDashboard({ crm: { dashboardFailing: { status: 503, slug: "service-unavailable", title: "The service is temporarily unavailable.", times: 1 } } });
    expect(await screen.findByRole("heading", { name: "The dashboard cannot be shown right now." })).toBeInTheDocument();
    expect(screen.getByText("Try again in a few minutes.")).toBeInTheDocument();
    expect(app.crm.dashboardReads()).toHaveLength(1);
    await noAxeViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    await figuresShown();
    expect(app.crm.dashboardReads()).toHaveLength(2);
  });

  it("A_404_reads_who_I_am_again_and_the_page_becomes_not_found", async () => {
    const app = openDashboard({ crm: { dashboardFailing: { status: 404, slug: "not-found", title: "The rooftop was not found.", times: 1 } } });
    const held = app.crm.hold("GET", "/api/crm/dashboard");
    await held.arrived;
    app.setStores([exampleStore]);
    held.release();
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(app.crm.dashboardReads()).toHaveLength(1);
  });

  it("A_salesperson_gets_not_found_no_menu_entry_and_no_request", async () => {
    const app = renderCrmArea("/crm/dashboard", { stores: [exampleStore] });
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(within(screen.getByRole("navigation", { name: "Main menu" })).queryByRole("link", { name: "Dashboard" })).not.toBeInTheDocument();
    await noAxeViolations();
    expect(app.crm.dashboardReads()).toEqual([]);
  });

  it("An_office_person_with_report_read_but_no_lead_read_gets_not_found_and_no_request", async () => {
    const app = renderCrmArea("/crm/dashboard", { stores: [office] });
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    await noAxeViolations();
    expect(app.crm.dashboardReads()).toEqual([]);
  });

  it("A_store_change_reads_that_store_from_its_own_default_days", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm/dashboard", {
      stores: [harbor, bayPacific, crmStore({ rooftopId: crmStoreIds.office, name: "Office Motors" })],
      crm: { dashboard: { [crmStoreIds.harbor]: dashboard(), [crmStoreIds.bay]: emptyDashboard() } },
    });
    await user.selectOptions(await screen.findByRole("combobox", { name: "Store" }), "Harbor Motors");
    await figuresShown();
    await user.click(quick("Last 7 days"));
    await waitFor(() => {
      expect(app.crm.dashboardReads().at(-1)).toEqual({ rooftopId: crmStoreIds.harbor, from: "2026-12-12", to: "2026-12-18" });
    });
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Bay Motors");
    // Bay Motors (first by name) was read on arrival; its own default days are shown again (still fresh, so not read twice), never
    // Harbor's last 7 days.
    expect(await screen.findByText("Bay Motors, 1 Dec 2026 to 18 Dec 2026")).toBeInTheDocument();
    await figuresShown();
    expect(figure("Leads")).toHaveTextContent("0");
    expect(app.crm.dashboardReads().filter((r) => r["rooftopId"] === crmStoreIds.bay)).toEqual([{ rooftopId: crmStoreIds.bay, from: "2026-12-01", to: "2026-12-18" }]);
    expect(quick("Month to date")).toHaveAttribute("aria-pressed", "true");
    expect(fromField()).toHaveValue("2026-12-01");
    const reads = app.crm.dashboardReads().length;
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Office Motors");
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(app.crm.dashboardReads()).toHaveLength(reads);
  });

  it("Refresh_reads_again_and_a_push_does_not", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const user = userEvent.setup({ advanceTimers: (ms) => vi.advanceTimersByTime(ms) });
      const app = openDashboard();
      await figuresShown();
      await user.click(screen.getByRole("button", { name: "Refresh" }));
      await waitFor(() => {
        expect(app.crm.dashboardReads()).toHaveLength(2);
      });
      await waitFor(() => {
        expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
      });
      act(() => {
        fakeRealtime().emitCrm("notify", "crm.lead.created", { leadId: "00000000-0000-4000-81ea-000000000001", rooftopId: storeId.toLowerCase() });
      });
      await act(async () => {
        await vi.advanceTimersByTimeAsync(16_000);
      });
      expect(app.crm.dashboardReads()).toHaveLength(2);
    } finally {
      vi.useRealTimers();
    }
  });

  it("The_days_are_kept_in_memory_only_and_forgotten_for_someone_else", async () => {
    const user = userEvent.setup();
    const app = openDashboard({ extra: <ReadMeAgain /> });
    await figuresShown();
    await user.click(quick("Last month"));
    await waitFor(() => {
      expect(app.crm.dashboardReads().at(-1)).toMatchObject({ from: "2026-11-01" });
    });
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    await user.click(within(menu()).getByRole("link", { name: "Dashboard" }));
    await figuresShown();
    expect(quick("Last month")).toHaveAttribute("aria-pressed", "true");
    expect(app.crm.dashboardReads().at(-1)).toMatchObject({ from: "2026-11-01", to: "2026-11-30" });
    const storage = (s: Storage) => Array.from({ length: s.length }, (_, i) => `${s.key(i) ?? ""}=${s.getItem(s.key(i) ?? "") ?? ""}`).join("\n");
    const kept = [...app.locations, JSON.stringify(window.history.state), storage(sessionStorage), storage(localStorage)];
    expect(kept.filter((text) => /2026-11|lastMonth|from=/.test(text))).toEqual([]);

    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    app.account.state.userId = "00000000-0000-4000-8000-0000000000b2";
    await user.click(screen.getByRole("button", { name: "Test: read who I am again" }));
    await waitFor(() => {
      expect(meReads(app)).toBeGreaterThanOrEqual(2);
    });
    await appSettled();
    await user.click(within(menu()).getByRole("link", { name: "Dashboard" }));
    await figuresShown();
    expect(quick("Month to date")).toHaveAttribute("aria-pressed", "true");
  });
});
