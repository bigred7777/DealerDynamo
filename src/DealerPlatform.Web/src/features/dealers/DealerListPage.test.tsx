import { focusManager } from "@tanstack/react-query";
import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { paths } from "../../app/paths";
import { routes } from "../../app/routes";
import { BackButton } from "../../test/BackButton";
import { fakeAccountServer, fakeEmail, fakePassword, fakeTotp } from "../../test/fakeAccount";
import {
  channel,
  fakeTenantId,
  fakeTenantList,
  manyTenants,
  tenantSummary,
  tenantWithoutSummary,
  type FakeTenantList,
  type TenantSummary,
} from "../../test/fixtures/tenants";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { appSettled } from "../../test/settled";
import { DealerListPage } from "./DealerListPage";
import { searchDebounceMs } from "./dealerListParams";

// "Today" for every test here: 10 Dec 2026, in the viewer's local time. The page never reads the real clock in these tests.
const today = new Date(2026, 11, 10, 9, 0);

const lakeside = tenantSummary({
  id: fakeTenantId(1),
  name: "Lakeside Example Autos",
  status: "Active",
  rooftopCount: 5,
  sms: channel(3, 5),
  email: channel(0, 5, true),
  createdAt: "2026-03-14T12:00:00Z",
});
const harbor = tenantSummary({
  id: fakeTenantId(2),
  name: "Harbor Sample Motors",
  status: "Trial",
  trialEndsAt: "2026-12-31T23:59:59Z",
  rooftopCount: 1,
  sms: channel(1, 1, true),
  email: channel(0, 1),
  createdAt: "2026-12-09T12:00:00Z",
});
const ridge = tenantSummary({
  id: fakeTenantId(3),
  name: "Ridgeline Demo Imports",
  status: "Suspended",
  rooftopCount: 0,
  sms: channel(0, 0),
  email: channel(0, 0),
  createdAt: "2025-06-02T12:00:00Z",
});
const pine = tenantSummary({ id: fakeTenantId(4), name: "Pine Test Cars", status: "Closed", createdAt: "2024-01-20T12:00:00Z" });
const summit = tenantSummary({
  id: fakeTenantId(5),
  name: "Summit Placeholder Group",
  status: "Trial",
  trialEndsAt: "2026-12-03T23:59:59Z",
  createdAt: "2026-11-01T12:00:00Z",
});
const dealers = [lakeside, harbor, ridge, pine, summit];

function signedInStaff() {
  const fake = fakeAccountServer({ kind: "staff", session: "full" });
  server.use(...fake.handlers);
  return fake;
}

/** The app at `path` (signed in as staff), with the dealer list at /dealers told that today is `today`. */
function renderDealers(path: string, list: FakeTenantList = fakeTenantList(dealers)) {
  signedInStaff();
  server.use(list.handler);
  const app = renderApp(path, <BackButton />, { routes: withRouteElement(routes, paths.dealers, <DealerListPage today={today} />) });
  return { app, list };
}

const table = () => screen.getByRole("table", { name: "Dealers" });
const findTable = () => screen.findByRole("table", { name: "Dealers" });
/** The body rows' dealer names, in order. */
const names = () =>
  within(table())
    .getAllByRole("rowheader")
    .map((cell) => cell.textContent);
const rowOf = (name: string) => {
  const row = within(table()).getByRole("rowheader", { name }).closest("tr");
  if (row === null) throw new Error(`No row for ${name}`);
  return row;
};
const search = () => screen.getByRole("searchbox", { name: "Search dealers" });
const statusFilter = () => screen.getByRole("combobox", { name: "Account status" });
const showClosed = () => screen.getByRole("checkbox", { name: "Show closed" });
const announcer = () => screen.getByTestId("dealer-results-announcer");
const busyRegion = () => {
  const region = screen.getByRole("region", { name: "Dealers" }).closest("[aria-busy]");
  if (region === null) throw new Error("No busy region");
  return region;
};
const queryOf = (params: URLSearchParams) => Object.fromEntries(params.entries());

describe("DealerListPage", () => {
  it("Shows_dealers_with_status_and_live_counts", async () => {
    const { app, list } = renderDealers("/dealers");
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    await screen.findByRole("rowheader", { name: "Harbor Sample Motors" });

    // Closed dealers are hidden by default; the server's order (by name) is kept.
    expect(names()).toEqual(["Harbor Sample Motors", "Lakeside Example Autos", "Ridgeline Demo Imports", "Summit Placeholder Group"]);
    expect(queryOf(list.requests[0] ?? new URLSearchParams())).toEqual({ skip: "0", take: "50" });

    // Column headers.
    const headers = within(table())
      .getAllByRole("columnheader")
      .map((cell) => cell.textContent);
    expect(headers).toEqual(["Dealer", "Account", "Stores", "Texting", "Email", "Created", "Actions"]);

    // The name links to the dealer.
    const link = within(rowOf("Lakeside Example Autos")).getByRole("link", { name: "Lakeside Example Autos" });
    expect(link).toHaveAttribute("href", paths.dealer(lakeside.id));

    const lake = within(rowOf("Lakeside Example Autos"));
    expect(lake.getByText("Active")).toHaveAttribute("data-tone", "good");
    expect(lake.getByText("5")).toBeInTheDocument();
    expect(lake.getByText("3 of 5 live")).toBeInTheDocument();
    expect(lake.getByText("Not started")).toBeInTheDocument();
    expect(lake.getByText("Own account")).toBeInTheDocument();
    expect(lake.getByText("14 Mar 2026")).toBeInTheDocument();

    const harborRow = within(rowOf("Harbor Sample Motors"));
    expect(harborRow.getByText("Trial until 31 Dec 2026")).toHaveAttribute("data-tone", "info");
    expect(harborRow.getByText("1 of 1 live")).toBeInTheDocument();
    expect(harborRow.getByText("9 Dec 2026")).toBeInTheDocument();

    const ridgeRow = within(rowOf("Ridgeline Demo Imports"));
    expect(ridgeRow.getByText("Suspended")).toHaveAttribute("data-tone", "warn");
    expect(ridgeRow.getAllByText("No stores")).toHaveLength(2);

    // Summary, announcement, the page's action and title.
    expect(screen.getByText("Showing 1 to 4 of 4")).toBeInTheDocument();
    expect(announcer()).toHaveTextContent("4 dealers");
    expect(screen.getByRole("link", { name: "New dealer" })).toHaveAttribute("href", paths.newDealer);
    await waitFor(() => {
      expect(document.title).toBe("Dealers · DealerDynamo");
    });
    expect(busyRegion()).toHaveAttribute("aria-busy", "false");
    expect(screen.getByRole("button", { name: "Previous" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Next" })).toBeDisabled();
    expect(app.location()).toBe("/dealers");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("shows a loading state the size of the table on first load, marked busy", async () => {
    renderDealers("/dealers", fakeTenantList(dealers, { delay: 800 }));
    await findTable();
    expect(screen.getByRole("status", { name: "Loading dealers" })).toBeInTheDocument();
    expect(busyRegion()).toHaveAttribute("aria-busy", "true");
    // The headers are there already, so the layout does not jump when the rows arrive.
    expect(within(table()).getAllByRole("columnheader")).toHaveLength(7);
    expect(await axe(document.body)).toHaveNoViolations();
    expect(await screen.findByRole("rowheader", { name: "Harbor Sample Motors" })).toBeInTheDocument();
    expect(screen.queryByRole("status", { name: "Loading dealers" })).not.toBeInTheDocument();
    expect(busyRegion()).toHaveAttribute("aria-busy", "false");
  });

  it("Search_is_debounced_and_in_the_url", async () => {
    // Arrive from another page, so Back has somewhere to go.
    const { app, list } = renderDealers(paths.newDealer);
    await screen.findByRole("heading", { level: 1, name: "New dealer" });
    await userEvent.setup().click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Dealers" }));
    await screen.findByRole("rowheader", { name: "Harbor Sample Motors" });
    expect(list.requests).toHaveLength(1);
    const before = app.locations.length;

    // The pause runs on a faked clock: moved on to just before its end, then past it.
    // (The faked clock also moves with real time, so the check before the end of the pause keeps a margin for the typing itself.)
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"], shouldAdvanceTime: true });
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi), delay: null });
    try {
      await user.type(search(), "  harbor ");
      // Nothing yet: neither the address nor a request.
      expect(app.location()).toBe("/dealers");
      expect(list.requests).toHaveLength(1);
      await act(async () => {
        await vi.advanceTimersByTimeAsync(searchDebounceMs - 100);
      });
      // Not before the pause after the last keystroke.
      expect(app.location()).toBe("/dealers");
      expect(list.requests).toHaveLength(1);
      await act(async () => {
        await vi.advanceTimersByTimeAsync(100);
      });
      // The search is trimmed and goes into the address once, as a replace, and one request is made with it.
      await waitFor(() => {
        expect(app.location()).toBe("/dealers?q=harbor");
      });
    } finally {
      vi.useRealTimers();
    }
    await waitFor(() => {
      expect(names()).toEqual(["Harbor Sample Motors"]);
    });
    expect(list.requests.map((r) => r.get("search"))).toEqual([null, "harbor"]);
    // The box keeps exactly what was typed.
    expect(search()).toHaveValue("  harbor ");
    expect(app.locations.length).toBe(before + 1);
    expect(announcer()).toHaveTextContent("1 dealer");

    // Back leaves the dealer list: typing did not add a history entry.
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await waitFor(() => {
      expect(app.location()).toBe(paths.newDealer);
    });
  });

  it("starts from the search in the address, follows Back, and resets the page when searching", async () => {
    const list = fakeTenantList([...manyTenants(120), harbor]);
    const { app } = renderDealers("/dealers?q=example&page=2", list);
    await screen.findByRole("rowheader", { name: "Example Motors 051" });
    expect(search()).toHaveValue("example");
    expect(queryOf(list.requests[0] ?? new URLSearchParams())).toEqual({ search: "example", skip: "50", take: "50" });

    const user = userEvent.setup();
    await user.clear(search());
    await user.type(search(), "harbor");
    await waitFor(() => {
      expect(app.location()).toBe("/dealers?q=harbor");
    });
    expect(await screen.findByRole("rowheader", { name: "Harbor Sample Motors" })).toBeInTheDocument();

    // Pressing Enter applies the search at once.
    await user.clear(search());
    await user.type(search(), "motors 00{Enter}");
    await waitFor(() => {
      expect(app.location()).toBe("/dealers?q=motors+00");
    });
    await screen.findByRole("rowheader", { name: "Example Motors 001" });
    expect(names()).toHaveLength(9);

    // A filter change is a history entry, a search is not: Back returns to the search before the filter, and the box follows.
    await user.selectOptions(statusFilter(), "Active");
    await waitFor(() => {
      expect(app.location()).toBe("/dealers?q=motors+00&status=Active");
    });
    await user.clear(search());
    await user.type(search(), "harbor");
    await waitFor(() => {
      expect(app.location()).toBe("/dealers?q=harbor&status=Active");
    });
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await waitFor(() => {
      expect(app.location()).toBe("/dealers?q=motors+00");
    });
    expect(search()).toHaveValue("motors 00");
    expect(statusFilter()).toHaveValue("All");
    await screen.findByRole("rowheader", { name: "Example Motors 001" });
  });

  it("Status_filter_and_show_closed", async () => {
    const { app, list } = renderDealers("/dealers");
    await screen.findByRole("rowheader", { name: "Harbor Sample Motors" });
    const user = userEvent.setup();

    expect(within(statusFilter()).getAllByRole("option").map((o) => o.textContent)).toEqual([
      "All",
      "Trial",
      "Active",
      "Suspended",
      "Closed",
    ]);
    expect(showClosed()).not.toBeChecked();

    // A status filter.
    await user.selectOptions(statusFilter(), "Suspended");
    await waitFor(() => {
      expect(names()).toEqual(["Ridgeline Demo Imports"]);
    });
    expect(app.location()).toBe("/dealers?status=Suspended");
    expect(queryOf(list.requests.at(-1) ?? new URLSearchParams())).toEqual({ status: "Suspended", skip: "0", take: "50" });

    // Closed turns Show closed on, checked and disabled, with the reason.
    await user.selectOptions(statusFilter(), "Closed");
    await waitFor(() => {
      expect(names()).toEqual(["Pine Test Cars"]);
    });
    expect(app.location()).toBe("/dealers?status=Closed");
    expect(queryOf(list.requests.at(-1) ?? new URLSearchParams())).toEqual({
      status: "Closed",
      includeClosed: "true",
      skip: "0",
      take: "50",
    });
    expect(showClosed()).toBeChecked();
    expect(showClosed()).toBeDisabled();
    expect(screen.getByText("Always on when the status is Closed.")).toBeInTheDocument();
    expect(within(rowOf("Pine Test Cars")).getByText("Closed")).toHaveAttribute("data-tone", "neutral");
    expect(await axe(document.body)).toHaveNoViolations();

    // Leaving Closed restores the previous choice (off).
    await user.selectOptions(statusFilter(), "All");
    await waitFor(() => {
      expect(names()).toHaveLength(4);
    });
    expect(app.location()).toBe("/dealers");
    expect(showClosed()).not.toBeChecked();
    expect(showClosed()).toBeEnabled();
    expect(screen.queryByText("Always on when the status is Closed.")).not.toBeInTheDocument();

    // Show closed on its own.
    await user.click(showClosed());
    await waitFor(() => {
      expect(names()).toHaveLength(5);
    });
    expect(app.location()).toBe("/dealers?closed=1");
    expect(queryOf(list.requests.at(-1) ?? new URLSearchParams())).toEqual({ includeClosed: "true", skip: "0", take: "50" });

    // With Show closed on, Closed and back keeps it on.
    await user.selectOptions(statusFilter(), "Closed");
    await waitFor(() => {
      expect(names()).toEqual(["Pine Test Cars"]);
    });
    await user.selectOptions(statusFilter(), "All");
    await waitFor(() => {
      expect(names()).toHaveLength(5);
    });
    expect(showClosed()).toBeChecked();
    expect(app.location()).toBe("/dealers?closed=1");

    // Filter changes are history entries: Back undoes the last one.
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await waitFor(() => {
      expect(app.location()).toBe("/dealers?status=Closed&closed=1");
    });
    expect(statusFilter()).toHaveValue("Closed");
  });

  it("Paging_requests_the_next_page_and_keeps_filters", async () => {
    const list = fakeTenantList([...manyTenants(132), ridge], { delay: 30 });
    const { app } = renderDealers("/dealers?q=example", list);
    await screen.findByRole("rowheader", { name: "Example Motors 001" });
    expect(screen.getByText("Showing 1 to 50 of 132")).toBeInTheDocument();
    expect(announcer()).toHaveTextContent("132 dealers, page 1 of 3");
    const previous = screen.getByRole("button", { name: "Previous" });
    const next = screen.getByRole("button", { name: "Next" });
    expect(previous).toBeDisabled();
    expect(next).toBeEnabled();

    const user = userEvent.setup();
    await user.click(next);
    expect(app.location()).toBe("/dealers?q=example&page=2");
    // While page 2 loads, page 1 stays on screen, marked busy, with "Updating" shown.
    expect(screen.getByRole("rowheader", { name: "Example Motors 001" })).toBeInTheDocument();
    expect(busyRegion()).toHaveAttribute("aria-busy", "true");
    expect(screen.getByText("Updating")).toBeInTheDocument();
    await screen.findByRole("rowheader", { name: "Example Motors 051" });
    expect(screen.queryByText("Updating")).not.toBeInTheDocument();
    expect(busyRegion()).toHaveAttribute("aria-busy", "false");
    expect(screen.getByText("Showing 51 to 100 of 132")).toBeInTheDocument();
    expect(announcer()).toHaveTextContent("132 dealers, page 2 of 3");
    expect(queryOf(list.requests.at(-1) ?? new URLSearchParams())).toEqual({ search: "example", skip: "50", take: "50" });

    // The last page: Next is disabled and focus moves to Previous instead of being lost.
    await user.click(next);
    await screen.findByRole("rowheader", { name: "Example Motors 101" });
    expect(app.location()).toBe("/dealers?q=example&page=3");
    expect(screen.getByText("Showing 101 to 132 of 132")).toBeInTheDocument();
    expect(names()).toHaveLength(32);
    expect(next).toBeDisabled();
    await waitFor(() => {
      expect(previous).toHaveFocus();
    });

    // Previous keeps the search too.
    await user.click(previous);
    await screen.findByRole("rowheader", { name: "Example Motors 051" });
    expect(app.location()).toBe("/dealers?q=example&page=2");

    // Back goes to the page before (paging is in the history).
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await screen.findByRole("rowheader", { name: "Example Motors 101" });
    expect(app.location()).toBe("/dealers?q=example&page=3");

    // A filter change goes back to page 1.
    await user.click(showClosed());
    await screen.findByRole("rowheader", { name: "Example Motors 001" });
    expect(app.location()).toBe("/dealers?q=example&closed=1");
  });

  it("shows the last page that exists when the page in the address is past the end", async () => {
    const list = fakeTenantList(manyTenants(132));
    const { app } = renderDealers("/dealers?page=9", list);
    await screen.findByRole("rowheader", { name: "Example Motors 101" });
    expect(app.location()).toBe("/dealers?page=3");
    expect(screen.queryByText(/No dealers/)).not.toBeInTheDocument();
    expect(list.requests.map((r) => r.get("skip"))).toEqual(["400", "100"]);
  });

  it("shows the loading state, never an empty state or impossible figures, while a past-the-end page is corrected", async () => {
    const list = fakeTenantList(manyTenants(132));
    signedInStaff();
    // The correcting request (page 3) is held, so the moment between the two answers can be watched.
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    let correcting = false;
    server.use(
      http.get("/ops/tenants", async ({ request }) => {
        if (new URL(request.url).searchParams.get("skip") === "100") {
          correcting = true;
          await gate;
        }
        return undefined;
      }),
      list.handler,
    );
    const seen: string[] = [];
    const observer = new MutationObserver(() => {
      seen.push(document.body.textContent);
    });
    observer.observe(document.body, { subtree: true, childList: true, characterData: true });
    const app = renderApp("/dealers?page=9", undefined, {
      routes: withRouteElement(routes, paths.dealers, <DealerListPage today={today} />),
    });
    await vi.waitFor(() => {
      expect(correcting).toBe(true);
    });
    await waitFor(() => {
      expect(document.body).toHaveTextContent("Loading dealers");
    });
    release();
    await screen.findByRole("rowheader", { name: "Example Motors 101" });
    observer.disconnect();
    expect(app.location()).toBe("/dealers?page=3");
    const before = seen.slice(0, seen.findIndex((text) => text.includes("Example Motors 101")));
    expect(before.some((text) => text.includes("Loading dealers"))).toBe(true);
    expect(before.filter((text) => /No open dealers|No dealers|Showing/.test(text))).toEqual([]);
    expect(screen.queryByRole("button", { name: "Next" })).toBeDisabled();
  });

  it("drops the page from the address when nothing is left to show", async () => {
    const list = fakeTenantList(manyTenants(132));
    const { app } = renderDealers("/dealers?page=3", list);
    await screen.findByRole("rowheader", { name: "Example Motors 101" });
    list.setItems([]);
    const queryClient = app.queryClient;
    await act(async () => {
      await queryClient.invalidateQueries({ queryKey: ["tenants", "list"] });
    });
    expect(await screen.findByRole("heading", { name: "No open dealers" })).toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
  });

  it("drops a search still waiting to be applied when the person goes Back", async () => {
    const { app } = renderDealers("/dealers");
    await screen.findByRole("rowheader", { name: "Harbor Sample Motors" });
    const user = userEvent.setup();
    await user.selectOptions(statusFilter(), "Active");
    await waitFor(() => {
      expect(app.location()).toBe("/dealers?status=Active");
    });
    // The search's pause runs on a faked clock, moved on past it below.
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"], shouldAdvanceTime: true });
    try {
      const typing = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      await typing.type(search(), "har");
      await typing.click(screen.getByRole("button", { name: "Test back" }));
      await waitFor(() => {
        expect(app.location()).toBe("/dealers");
      });
      expect(search()).toHaveValue("");
      // Well past the pause: the search was not applied to the entry Back landed on.
      await act(async () => {
        await vi.advanceTimersByTimeAsync(searchDebounceMs + 150);
      });
    } finally {
      vi.useRealTimers();
    }
    expect(app.location()).toBe("/dealers");
    expect(app.locations.filter((location) => location.includes("q="))).toEqual([]);
    expect(names()).toHaveLength(4);
  });

  it("falls back to defaults for unknown or malformed values in the address", async () => {
    const { list } = renderDealers("/dealers?status=bogus&page=abc&closed=yes&q=");
    await screen.findByRole("rowheader", { name: "Harbor Sample Motors" });
    expect(queryOf(list.requests[0] ?? new URLSearchParams())).toEqual({ skip: "0", take: "50" });
    expect(statusFilter()).toHaveValue("All");
    expect(showClosed()).not.toBeChecked();
  });

  it("Ended_trial_is_flagged", async () => {
    renderDealers("/dealers");
    await screen.findByRole("rowheader", { name: "Summit Placeholder Group" });
    const ended = within(rowOf("Summit Placeholder Group")).getByText("Trial ended 3 Dec 2026");
    expect(ended).toHaveAttribute("data-tone", "warn");
    expect(within(rowOf("Harbor Sample Motors")).getByText("Trial until 31 Dec 2026")).toHaveAttribute("data-tone", "info");
  });

  it("Row_without_summary_says_so", async () => {
    const broken = tenantWithoutSummary({ id: fakeTenantId(9), name: "Brookside Fictional Auto", status: "Active" });
    renderDealers("/dealers", fakeTenantList([broken, lakeside]));
    await screen.findByRole("rowheader", { name: "Brookside Fictional Auto" });
    const row = within(rowOf("Brookside Fictional Auto"));
    // Stores, Texting and Email each say so; the rest of the row is there and the link works.
    expect(row.getAllByText("Figures unavailable")).toHaveLength(3);
    expect(row.getByRole("link", { name: "Brookside Fictional Auto" })).toHaveAttribute("href", paths.dealer(broken.id));
    expect(row.getByText("Active")).toBeInTheDocument();
    expect(row.getByText("9 Dec 2026")).toBeInTheDocument();
    // The other rows are unaffected.
    expect(within(rowOf("Lakeside Example Autos")).getByText("3 of 5 live")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Failed_load_offers_retry", async () => {
    let fail = true;
    let calls = 0;
    signedInStaff();
    server.use(
      http.get("/ops/tenants", () => {
        calls += 1;
        if (fail) return problemResponse(503, "unavailable", "Service unavailable");
        return HttpResponse.json({ total: 1, items: [harbor] });
      }),
    );
    renderApp("/dealers", undefined, { routes: withRouteElement(routes, paths.dealers, <DealerListPage today={today} />) });

    const alert = await screen.findByRole("alert");
    // The app's query rules tried twice more before giving up.
    expect(calls).toBe(3);
    expect(within(alert).getByRole("heading", { name: "The dealer list could not be loaded" })).toBeInTheDocument();
    expect(alert).toHaveTextContent("Something went wrong on our side. Try again in a few minutes.");
    // The page around it is still there: heading, filters, New dealer.
    expect(screen.getByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    expect(search()).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "New dealer" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    fail = false;
    await userEvent.setup().click(within(alert).getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("rowheader", { name: "Harbor Sample Motors" })).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    // "Try again" is gone with the error: focus goes to the table's region.
    await waitFor(() => {
      expect(screen.getByRole("region", { name: "Dealers" })).toHaveFocus();
    });
  });

  it("keeps the list on screen when a refresh fails, and says it may be out of date", async () => {
    let fail = false;
    signedInStaff();
    server.use(
      http.get("/ops/tenants", () =>
        fail ? problemResponse(500, "server-error", "Server error") : HttpResponse.json({ total: 1, items: [harbor] }),
      ),
    );
    const app = renderApp("/dealers", undefined, { routes: withRouteElement(routes, paths.dealers, <DealerListPage today={today} />) });
    await screen.findByRole("rowheader", { name: "Harbor Sample Motors" });

    fail = true;
    await act(async () => {
      await app.queryClient.refetchQueries({ queryKey: ["tenants", "list"] });
    });
    const warning = await screen.findByText("The list could not be refreshed");
    expect(screen.getByRole("rowheader", { name: "Harbor Sample Motors" })).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    const banner = warning.closest("[role=status]");
    if (!(banner instanceof HTMLElement)) throw new Error("No banner");
    expect(banner).toHaveTextContent("The dealers below may be out of date.");
    // The polite announcer says it too, since a status mounted with its words is often not read.
    expect(announcer()).toHaveTextContent("The list could not be refreshed. The dealers below may be out of date.");
    expect(await axe(document.body)).toHaveNoViolations();

    fail = false;
    await userEvent.setup().click(within(banner).getByRole("button", { name: "Try again" }));
    await waitFor(() => {
      expect(screen.queryByText("The list could not be refreshed")).not.toBeInTheDocument();
    });
    expect(screen.getByRole("rowheader", { name: "Harbor Sample Motors" })).toBeInTheDocument();
    // The button is gone: focus goes to the table's region instead of being lost.
    await waitFor(() => {
      expect(screen.getByRole("region", { name: "Dealers" })).toHaveFocus();
    });
    expect(announcer()).toHaveTextContent("1 dealer");
  });

  it("offers no retry when a refresh is refused, and says why", async () => {
    let refuse = false;
    signedInStaff();
    server.use(
      http.get("/ops/tenants", () =>
        refuse ? problemResponse(403, "forbidden", "Forbidden") : HttpResponse.json({ total: 1, items: [harbor] }),
      ),
    );
    const app = renderApp("/dealers", undefined, { routes: withRouteElement(routes, paths.dealers, <DealerListPage today={today} />) });
    await screen.findByRole("rowheader", { name: "Harbor Sample Motors" });
    refuse = true;
    await act(async () => {
      await app.queryClient.refetchQueries({ queryKey: ["tenants", "list"] });
    });
    const title = await screen.findByText("You do not have access to the dealer list");
    const banner = title.closest("[role=status]");
    if (!(banner instanceof HTMLElement)) throw new Error("No banner");
    expect(banner).toHaveTextContent("If you think you should, ask whoever manages staff accounts.");
    expect(within(banner).queryByRole("button", { name: "Try again" })).not.toBeInTheDocument();
  });

  it("shows Updating only for a change the person made, and does not refetch on every return to the tab", async () => {
    const list = fakeTenantList(dealers, { delay: 100 });
    const { app } = renderDealers("/dealers", list);
    await screen.findByRole("rowheader", { name: "Harbor Sample Motors" });
    expect(list.requests).toHaveLength(1);

    // Returning to the tab soon after: no request.
    act(() => {
      focusManager.setFocused(false);
      focusManager.setFocused(true);
    });
    focusManager.setFocused(undefined);
    await appSettled();
    expect(list.requests).toHaveLength(1);

    // A refresh in the background (here forced): no "Updating", not busy.
    let refreshing: Promise<void> | undefined;
    act(() => {
      refreshing = app.queryClient.refetchQueries({ queryKey: ["tenants", "list"] });
    });
    await waitFor(() => {
      expect(list.requests).toHaveLength(2);
    });
    expect(screen.queryByText("Updating")).not.toBeInTheDocument();
    expect(busyRegion()).toHaveAttribute("aria-busy", "false");
    await act(async () => {
      await refreshing;
    });
  });

  it("shows the error, not the previous page's rows, when the next page cannot be loaded", async () => {
    const list = fakeTenantList(manyTenants(132));
    signedInStaff();
    server.use(
      http.get("/ops/tenants", ({ request }) =>
        new URL(request.url).searchParams.get("skip") === "50" ? problemResponse(503, "unavailable", "Service unavailable") : undefined,
      ),
      list.handler,
    );
    const app = renderApp("/dealers", undefined, { routes: withRouteElement(routes, paths.dealers, <DealerListPage today={today} />) });
    await screen.findByRole("rowheader", { name: "Example Motors 001" });
    await userEvent.setup().click(screen.getByRole("button", { name: "Next" }));
    expect(await screen.findByRole("heading", { name: "The dealer list could not be loaded" })).toBeInTheDocument();
    expect(app.location()).toBe("/dealers?page=2");
    expect(screen.queryByRole("rowheader", { name: "Example Motors 001" })).not.toBeInTheDocument();
    expect(screen.queryByText(/^Showing/)).not.toBeInTheDocument();
    // The filters are still there to change course.
    expect(search()).toBeInTheDocument();
  });

  it("offers retry when the server cannot be reached", async () => {
    signedInStaff();
    server.use(http.get("/ops/tenants", () => HttpResponse.error()));
    renderApp("/dealers", undefined, { routes: withRouteElement(routes, paths.dealers, <DealerListPage today={today} />) });
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("The server could not be reached. Check your connection and try again.");
    expect(within(alert).getByRole("button", { name: "Try again" })).toBeInTheDocument();
  });

  it("offers no retry for a request the server refused as invalid", async () => {
    signedInStaff();
    server.use(
      http.get("/ops/tenants", () =>
        problemResponse(400, "validation-failed", "The search is not valid.", { errors: { search: "At most 100 characters." } }),
      ),
    );
    renderApp("/dealers", undefined, { routes: withRouteElement(routes, paths.dealers, <DealerListPage today={today} />) });
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("The search is not valid.");
    expect(within(alert).queryByRole("button", { name: "Try again" })).not.toBeInTheDocument();
  });

  it("explains a refusal without offering to retry", async () => {
    signedInStaff();
    server.use(http.get("/ops/tenants", () => problemResponse(403, "forbidden", "Forbidden")));
    renderApp("/dealers", undefined, { routes: withRouteElement(routes, paths.dealers, <DealerListPage today={today} />) });
    const alert = await screen.findByRole("alert");
    expect(within(alert).getByRole("heading", { name: "You do not have access to the dealer list" })).toBeInTheDocument();
    expect(within(alert).queryByRole("button", { name: "Try again" })).not.toBeInTheDocument();
  });

  it("shows no error for an ended session: the person is taken to sign in", async () => {
    const fake = signedInStaff();
    server.use(
      http.get("/ops/tenants", () => {
        fake.state.session = "none";
        return problemResponse(401, "unauthenticated", "Sign-in required.");
      }),
    );
    const app = renderApp("/dealers", undefined, { routes: withRouteElement(routes, paths.dealers, <DealerListPage today={today} />) });
    await waitFor(() => {
      expect(app.location()).toMatch(/^\/sign-in/);
    });
    expect(screen.queryByText("The dealer list could not be loaded")).not.toBeInTheDocument();
  });

  it("sign-out leaves the cache empty, asks for nothing more, and the next account never sees the old rows", async () => {
    const first = fakeAccountServer({ kind: "staff", session: "full", accountId: "00000000-0000-4000-8000-0000000000e1" });
    let current = first;
    let requests = 0;
    const rowsFor = (fake: typeof first) => (fake === first ? [lakeside] : [harbor]);
    server.use(
      http.post("/api/account/logout", () => {
        current.state.session = "none";
        return new HttpResponse(null, { status: 204 });
      }),
      http.get("/ops/tenants", () => {
        requests += 1;
        if (current.state.session !== "full") return problemResponse(401, "unauthenticated", "Sign-in required.");
        const items = rowsFor(current);
        return HttpResponse.json({ total: items.length, items });
      }),
      ...first.handlers,
    );
    const seen: string[] = [];
    const observer = new MutationObserver(() => {
      seen.push(document.body.textContent);
    });
    const app = renderApp("/dealers", undefined, { routes: withRouteElement(routes, paths.dealers, <DealerListPage today={today} />) });
    await screen.findByRole("rowheader", { name: "Lakeside Example Autos" });
    const before = requests;

    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Sign out" }));
    expect(await screen.findByLabelText(/^Email address/)).toBeInTheDocument();
    expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
    await appSettled();
    expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
    expect(requests).toBe(before);

    // Someone else signs in on the same browser.
    const second = fakeAccountServer({ kind: "staff", accountId: "00000000-0000-4000-8000-0000000000e2" });
    current = second;
    server.use(...second.handlers);
    observer.observe(document.body, { subtree: true, childList: true, characterData: true });
    await user.type(screen.getByLabelText(/^Email address/), fakeEmail.staff);
    await user.type(screen.getByLabelText(/^Password/), fakePassword);
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    await user.type(await screen.findByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(await screen.findByRole("rowheader", { name: "Harbor Sample Motors" })).toBeInTheDocument();
    observer.disconnect();
    expect(app.location()).toBe("/dealers");
    expect(seen.some((text) => text.includes("Lakeside Example Autos"))).toBe(false);
  });

  it("Empty_result_explains_and_offers_clear_filters", async () => {
    const { app } = renderDealers("/dealers?q=nothing&status=Active");
    const empty = await screen.findByRole("heading", { name: "No dealers match" });
    expect(empty.parentElement).toHaveTextContent("Try a different search or status, or clear the filters.");
    expect(announcer()).toHaveTextContent("No dealers match");
    expect(screen.queryByText(/^Showing/)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Clear filters" }));
    await waitFor(() => {
      expect(names()).toHaveLength(4);
    });
    expect(app.location()).toBe("/dealers");
    expect(search()).toHaveValue("");
    expect(statusFilter()).toHaveValue("All");
    // Focus is not lost with the button: it goes to the search box.
    expect(search()).toHaveFocus();
  });

  it("says when there are no dealers at all and points to New dealer", async () => {
    renderDealers("/dealers?closed=1", fakeTenantList([]));
    expect(await screen.findByRole("heading", { name: "No dealers yet" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Clear filters" })).not.toBeInTheDocument();
    expect(screen.getByText(/Use New dealer to add the first one\./)).toBeInTheDocument();
  });

  it("says when only closed dealers exist and they are hidden", async () => {
    const onlyClosed: TenantSummary[] = [pine];
    renderDealers("/dealers", fakeTenantList(onlyClosed));
    expect(await screen.findByRole("heading", { name: "No open dealers" })).toBeInTheDocument();
    expect(screen.getByText(/Closed dealers are hidden\. Turn on Show closed to see them\./)).toBeInTheDocument();
  });
});
