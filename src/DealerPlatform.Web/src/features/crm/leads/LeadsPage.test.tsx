import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaOptions } from "../../../test/crmArea";
import { fakeMe } from "../../../test/fakeAccount";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { crmStore, crmStoreIds, exampleStore, fullDay, managerCodes } from "../../../test/fixtures/crm";
import { listedLead, type LeadDetail } from "../../../test/fixtures/crmLeads";
import { appSettled } from "../../../test/settled";
import { useAuth } from "../../../app/useAuth";

/**
 * The Leads list (design 5.2 screen 2, `/crm/leads`): the selected store's leads, newest first, 25 a page, filtered by status, who has
 * them and the store days they arrived on. Filters and the page live in memory only; My day's link brings "New and mine" once. The
 * clock reads 10:00 AM Eastern on 18 Dec 2026.
 */
const manager = crmStore({ ...exampleStore, roles: ["SalesManager"], permissions: managerCodes });
const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", roles: ["SalesManager"], permissions: managerCodes });
const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
const storeKey = exampleStore.rooftopId.toLowerCase();

/** `count` leads at Example Motors, newest first (lead 1 an hour ago). */
const many = (count: number, overrides: Partial<LeadDetail> = {}) => Array.from({ length: count }, (_, i) => listedLead(i + 1, overrides));

async function openLeads(leads: LeadDetail[], options: CrmAreaOptions = {}, route = "/crm/leads") {
  const app = renderCrmArea(route, { ...options, crm: { ...options.crm, leads: { ...options.crm?.leads, leads } } });
  expect(await screen.findByRole("heading", { level: 1, name: "Leads" })).toBeInTheDocument();
  return app;
}

type App = Awaited<ReturnType<typeof openLeads>>;
const listReads = (app: App) => app.crm.leadRequests.filter((r) => r.operation === "listLeads");
const lastQuery = (app: App) => listReads(app).at(-1)?.query;
const table = () => screen.getByRole("table", { name: /^Leads at / });
const bodyRows = () => within(table()).getAllByRole("row").slice(1);
const cells = (row: HTMLElement) => within(row).getAllByRole("cell").map((c) => c.textContent);
const statusLine = () => screen.getByTestId("leads-status");
const filters = () => screen.getByRole("form", { name: "Filter leads" });
const statusFilter = () => within(filters()).getByRole("combobox", { name: "Status" });
const assignedFilter = () => within(filters()).getByRole("combobox", { name: /^Assigned to/ });
const show = () => within(filters()).getByRole("button", { name: "Show leads" });
const pager = () => screen.getByRole("navigation", { name: "Lead pages" });

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

async function rowsShown(count: number) {
  await waitFor(() => {
    expect(bodyRows()).toHaveLength(count);
  });
}

describe("LeadsPage", () => {
  it("Loading_shows_a_status", async () => {
    const app = renderCrmArea("/crm/leads", { crm: { leads: { leads: many(2) } } });
    const held = app.crm.hold("GET", "/api/leads");
    await held.arrived;
    expect(await screen.findByRole("heading", { level: 1, name: "Leads" })).toBeInTheDocument();
    expect(screen.getByRole("status", { name: "Loading leads" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    expect(await screen.findByRole("table", { name: "Leads at Example Motors" })).toBeInTheDocument();
  });

  it("Failed_says_so_and_Try_again_reads_again", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm/leads", { crm: { leads: { leads: many(2), refuse: { listLeads: { status: 500, slug: "server-error", times: 3 } } } } });
    expect(await screen.findByRole("heading", { level: 2, name: "The leads could not be loaded" })).toBeInTheDocument();
    await noAxeViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("table", { name: "Leads at Example Motors" })).toBeInTheDocument();
    expect(listReads(app).length).toBeGreaterThanOrEqual(4);
  });

  it("A_store_with_no_leads_says_so_and_offers_New_lead", async () => {
    await openLeads([]);
    expect(await screen.findByText("No leads at Example Motors yet.")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "New lead" })).toHaveAttribute("href", "/crm/leads/new");
    await noAxeViolations();
  });

  it("No_match_says_No_leads_match_these_filters_and_offers_Clear_filters", async () => {
    const user = userEvent.setup();
    await openLeads(many(3));
    await rowsShown(3);
    await user.selectOptions(statusFilter(), "Lost");
    await user.click(show());
    await waitFor(() => {
      expect(statusLine()).toHaveTextContent("No leads match these filters.");
    });
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(screen.queryByText("No leads at Example Motors yet.")).not.toBeInTheDocument();
    await noAxeViolations();
    await user.click(within(filters()).getByRole("button", { name: "Clear filters" }));
    await rowsShown(3);
    expect(statusFilter()).toHaveValue("");
    expect(statusFilter()).toHaveFocus();
  });

  it("Rows_show_customer_source_type_status_received_in_store_time_and_assignee", async () => {
    await openLeads(
      [
        listedLead(1),
        listedLead(2, { status: "Working", type: "Service", leadSourceName: "Phone-up", assignedUserId: null, assignedUserDisplayName: null, firstResponseAt: "2026-12-18T12:05:00Z" }),
        listedLead(3, { customerDisplayName: null, status: "Duplicate", assignedUserId: null, assignedUserDisplayName: null }),
        listedLead(4, { assignedUserId: "00000000-0000-4000-8000-0000000000b7", assignedUserDisplayName: null, status: "Converted" }),
      ],
      { viewerZone: "America/Los_Angeles" },
    );
    await rowsShown(4);
    expect(within(table()).getAllByRole("columnheader").map((c) => c.textContent)).toEqual(["Customer", "Source", "Type", "Status", "Received", "Assigned to"]);
    expect(cells(bodyRows()[0] as HTMLElement)).toEqual(["Example Cars Online", "Sales", "NewNot answered yet", "18 Dec 2026, 9:00 AM", "Dana Example"]);
    expect(within(bodyRows()[0] as HTMLElement).getByRole("rowheader")).toHaveTextContent("Jordan Sample");
    expect(cells(bodyRows()[1] as HTMLElement)).toEqual(["Phone-up", "Service", "Working", "18 Dec 2026, 8:00 AM", "Nobody"]);
    expect(within(bodyRows()[2] as HTMLElement).getByRole("rowheader")).toHaveTextContent("Customer with no name");
    expect(cells(bodyRows()[2] as HTMLElement)[2]).toBe("Duplicate");
    expect(cells(bodyRows()[3] as HTMLElement)).toEqual(["Example Cars Online", "Sales", "Converted", "18 Dec 2026, 6:00 AM", "Name unavailable"]);
    // Times are the store's (Eastern) for a viewer in Pacific time, and the header says which zone.
    expect(screen.getByText(/Times are in Eastern Time/)).toBeInTheDocument();
    expect(screen.getByText("Newest first.")).toBeInTheDocument();
    expect(statusLine()).toHaveTextContent("4 leads");
    await noAxeViolations();
  });

  it("Rows_link_to_the_lead_page_by_id_only", async () => {
    const leads = many(2);
    await openLeads(leads);
    await rowsShown(2);
    const links = within(table()).getAllByRole("link");
    expect(links.map((l) => l.getAttribute("href"))).toEqual(leads.map((l) => `/crm/leads/${l.id}`));
  });

  it("with the names key unreachable the rows show Name unavailable and the page is not an error", async () => {
    await openLeads(many(3), { crm: { leads: { namesUnavailable: true } } });
    await rowsShown(3);
    expect(bodyRows().map((row) => cells(row)[4])).toEqual(["Name unavailable", "Name unavailable", "Name unavailable"]);
    expect(bodyRows().map((row) => within(row).getByRole("rowheader").textContent)).toEqual(["Jordan Sample", "Casey Placeholder", "Riley Example"]);
    expect(screen.queryByRole("heading", { name: "The leads could not be loaded" })).not.toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("Filters_are_sent_on_Show_leads_and_never_as_chosen", async () => {
    const user = userEvent.setup();
    const app = await openLeads(many(3));
    await rowsShown(3);
    expect(lastQuery(app)).toEqual({ rooftopId: exampleStore.rooftopId, page: "1", pageSize: "25" });
    const reads = listReads(app).length;
    await user.selectOptions(statusFilter(), "Working");
    await user.selectOptions(assignedFilter(), "Me");
    fireEvent.change(within(filters()).getByLabelText("Received from"), { target: { value: "2026-12-01" } });
    fireEvent.change(within(filters()).getByLabelText("Received to"), { target: { value: "2026-12-18" } });
    await appSettled();
    expect(listReads(app)).toHaveLength(reads);
    await user.click(show());
    await waitFor(() => {
      expect(lastQuery(app)).toEqual({
        rooftopId: exampleStore.rooftopId,
        status: "Working",
        assignedTo: "me",
        receivedFrom: "2026-12-01T05:00:00.000Z",
        receivedTo: "2026-12-19T04:59:59.999Z",
        page: "1",
        pageSize: "25",
      });
    });
  });

  it("A_first_day_after_the_last_is_refused_without_a_request", async () => {
    const user = userEvent.setup();
    const app = await openLeads(many(1));
    await rowsShown(1);
    const reads = listReads(app).length;
    fireEvent.change(within(filters()).getByLabelText("Received from"), { target: { value: "2026-12-18" } });
    fireEvent.change(within(filters()).getByLabelText("Received to"), { target: { value: "2026-12-01" } });
    await user.click(show());
    expect(await screen.findByText("The first day must be on or before the last day.")).toBeInTheDocument();
    expect(within(filters()).getByLabelText("Received to")).toHaveFocus();
    expect(listReads(app)).toHaveLength(reads);
    await noAxeViolations();
  });

  it("Nobody_is_offered_only_with_lead_assign_at_the_selected_store", async () => {
    const options = () => within(assignedFilter()).getAllByRole("option").map((o) => o.textContent);
    await openLeads(many(1));
    expect(options()).toEqual(["Anyone", "Me"]);
  });

  it("A_manager_filters_unassigned_leads", async () => {
    const user = userEvent.setup();
    const app = await openLeads([listedLead(1), listedLead(2, { assignedUserId: null, assignedUserDisplayName: null, bdcUserId: fakeMe.userId })], {
      stores: [manager],
    });
    await rowsShown(2);
    expect(within(assignedFilter()).getAllByRole("option").map((o) => o.textContent)).toEqual(["Anyone", "Me", "Nobody"]);
    expect(assignedFilter()).toHaveAccessibleDescription("No salesperson yet. Duplicates are never assigned.");
    await user.selectOptions(assignedFilter(), "Nobody");
    await user.click(show());
    await rowsShown(1);
    expect(lastQuery(app)).toMatchObject({ assignedTo: "unassigned" });
    expect(cells(bodyRows()[0] as HTMLElement)[4]).toBe("Nobody");
    await noAxeViolations();
  });

  it("Paging_keeps_rows_only_for_the_same_filters", async () => {
    const user = userEvent.setup();
    const app = await openLeads(many(30));
    await rowsShown(25);
    expect(statusLine()).toHaveTextContent("30 leads");
    let held = app.crm.hold("GET", "/api/leads");
    await user.click(within(pager()).getByRole("button", { name: "Next" }));
    await held.arrived;
    // The page being left stays while the next one loads, and the pager says it is busy.
    expect(bodyRows()).toHaveLength(25);
    held.release();
    await rowsShown(5);
    expect(lastQuery(app)).toMatchObject({ page: "2" });
    // A new filter is another list: no old rows and no old count while it loads.
    held = app.crm.hold("GET", "/api/leads");
    await user.selectOptions(statusFilter(), "New");
    await user.click(show());
    await held.arrived;
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(screen.getByRole("status", { name: "Loading leads" })).toBeInTheDocument();
    expect(statusLine()).toHaveTextContent("");
    held.release();
    await rowsShown(25);
    expect(lastQuery(app)).toMatchObject({ page: "1", status: "New" });
  });

  it("The_store_selector_reads_that_store_from_page_one_and_drops_Nobody_where_not_allowed", async () => {
    const user = userEvent.setup();
    const harborLeads = many(30, { rooftopId: crmStoreIds.harbor, assignedUserId: null, assignedUserDisplayName: null });
    const bayLeads = Array.from({ length: 2 }, (_, i) => listedLead(40 + i, { rooftopId: crmStoreIds.bay }));
    const app = await openLeads([...harborLeads, ...bayLeads], { stores: [harbor, bay], crm: {} });
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    await rowsShown(25);
    await user.selectOptions(statusFilter(), "New");
    await user.selectOptions(assignedFilter(), "Nobody");
    await user.click(show());
    await waitFor(() => {
      expect(lastQuery(app)).toMatchObject({ rooftopId: crmStoreIds.harbor, assignedTo: "unassigned", status: "New" });
    });
    await rowsShown(25);
    await user.click(within(pager()).getByRole("button", { name: "Next" }));
    await rowsShown(5);
    expect(lastQuery(app)).toMatchObject({ rooftopId: crmStoreIds.harbor, page: "2" });
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Bay Motors");
    await waitFor(() => {
      expect(lastQuery(app)).toEqual({ rooftopId: crmStoreIds.bay, status: "New", page: "1", pageSize: "25" });
    });
    expect(await screen.findByText("Showing every lead: you cannot see unassigned leads at Bay Motors.")).toBeInTheDocument();
    expect(statusFilter()).toHaveValue("New");
    expect(within(assignedFilter()).getAllByRole("option").map((o) => o.textContent)).toEqual(["Anyone", "Me"]);
    expect(assignedFilter()).toHaveValue("");
    await rowsShown(2);
    expect(screen.getByRole("table", { name: "Leads at Bay Motors" })).toBeInTheDocument();
  });

  it("My_day_s_link_opens_New_and_Me_then_the_address_is_plain", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm", {
      crm: { myDay: { [storeKey]: fullDay({ more: true }) }, leads: { leads: [listedLead(1), listedLead(2, { firstResponseAt: "2026-12-18T13:00:00Z" })] } },
    });
    await user.click(await screen.findByRole("link", { name: "See all: New leads waiting for you" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Leads" })).toBeInTheDocument();
    await rowsShown(2);
    expect(listReads(app)).toHaveLength(1);
    expect(lastQuery(app)).toEqual({ rooftopId: exampleStore.rooftopId, status: "New", assignedTo: "me", page: "1", pageSize: "25" });
    expect(statusFilter()).toHaveValue("New");
    expect(assignedFilter()).toHaveValue("me");
    await waitFor(() => {
      expect(app.location()).toBe("/crm/leads");
    });
    expect(app.states.at(-1) ?? null).toBeNull();
    expect(screen.getByText(/^New leads assigned to you, including any already answered\./)).toBeInTheDocument();
    expect(cells(bodyRows()[0] as HTMLElement)[2]).toBe("NewNot answered yet");
    expect(cells(bodyRows()[1] as HTMLElement)[2]).toBe("New");
    await noAxeViolations();
  });

  it("Not_answered_marks_only_open_leads_nobody_answered", async () => {
    await openLeads([
      listedLead(1, { status: "New" }),
      listedLead(2, { status: "Working" }),
      listedLead(3, { status: "Working", firstResponseAt: "2026-12-18T12:00:00Z" }),
      listedLead(4, { status: "Lost" }),
      listedLead(5, { status: "Duplicate" }),
    ]);
    await rowsShown(5);
    expect(bodyRows().map((row) => cells(row)[2])).toEqual(["NewNot answered yet", "WorkingNot answered yet", "Working", "Lost", "Duplicate"]);
    // The My day note shows only for New and Me.
    expect(screen.queryByText(/^New leads assigned to you/)).not.toBeInTheDocument();
  });

  // Task 14 review I1: the store changed on another page; the kept filters were for the old store.
  it("A_store_changed_on_My_day_opens_Leads_at_page_one_and_says_Nobody_was_dropped", async () => {
    const user = userEvent.setup();
    const harborLeads = many(30, { rooftopId: crmStoreIds.harbor, assignedUserId: null, assignedUserDisplayName: null });
    const bayLeads = Array.from({ length: 2 }, (_, i) => listedLead(40 + i, { rooftopId: crmStoreIds.bay }));
    const app = await openLeads([...harborLeads, ...bayLeads], { stores: [harbor, bay], crm: {} });
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    await rowsShown(25);
    await user.selectOptions(statusFilter(), "New");
    await user.selectOptions(assignedFilter(), "Nobody");
    await user.click(show());
    await rowsShown(25);
    await user.click(within(pager()).getByRole("button", { name: "Next" }));
    await rowsShown(5);
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Bay Motors");
    await user.click(within(menu()).getByRole("link", { name: "Leads" }));
    await screen.findByRole("heading", { level: 1, name: "Leads" });
    await rowsShown(2);
    expect(lastQuery(app)).toEqual({ rooftopId: crmStoreIds.bay, status: "New", page: "1", pageSize: "25" });
    expect(screen.getByText("Showing every lead: you cannot see unassigned leads at Bay Motors.")).toBeInTheDocument();
    expect(statusFilter()).toHaveValue("New");
    expect(assignedFilter()).toHaveValue("");
    await noAxeViolations();
  });

  it("Kept_filters_are_forgotten_when_someone_else_signs_in", async () => {
    const user = userEvent.setup();
    const app = await openLeads(many(30), { extra: <ReadMeAgain /> });
    await rowsShown(25);
    await user.selectOptions(statusFilter(), "New");
    await user.click(show());
    await rowsShown(25);
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    // Someone else signed in in this browser: the next check of who is signed in finds them.
    app.account.state.userId = "00000000-0000-4000-8000-0000000000b2";
    await user.click(screen.getByRole("button", { name: "Test: read who I am again" }));
    await waitFor(() => {
      expect(app.account.requests.filter((r) => r.path === "/api/me").length).toBeGreaterThanOrEqual(2);
    });
    await appSettled();
    await user.click(within(menu()).getByRole("link", { name: "Leads" }));
    await screen.findByRole("heading", { level: 1, name: "Leads" });
    await rowsShown(25);
    expect(statusFilter()).toHaveValue("");
    expect(lastQuery(app)).toEqual({ rooftopId: exampleStore.rooftopId, page: "1", pageSize: "25" });
  });

  it("An_address_with_other_values_is_cleaned_and_reads_the_kept_filters", async () => {
    const app = await openLeads(many(2), {}, "/crm/leads?assigned=unassigned&page=3");
    await rowsShown(2);
    await waitFor(() => {
      expect(app.location()).toBe("/crm/leads");
    });
    expect(lastQuery(app)).toEqual({ rooftopId: exampleStore.rooftopId, page: "1", pageSize: "25" });
  });

  it("Filters_and_page_are_kept_on_Back_from_a_lead", async () => {
    const user = userEvent.setup();
    await openLeads(many(30));
    await rowsShown(25);
    await user.selectOptions(statusFilter(), "New");
    await user.click(show());
    await rowsShown(25);
    await user.click(within(pager()).getByRole("button", { name: "Next" }));
    await rowsShown(5);
    await user.click(within(table()).getAllByRole("link")[0] as HTMLElement);
    await screen.findByRole("region", { name: "Lead" });
    await user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Leads" }));
    await screen.findByRole("heading", { level: 1, name: "Leads" });
    expect(statusFilter()).toHaveValue("New");
    await rowsShown(5);
  });

  it("Filters_never_reach_the_address_storage_history_or_title", async () => {
    const user = userEvent.setup();
    const calls = (["log", "info", "warn", "error", "debug"] as const).map((name) => vi.spyOn(console, name));
    const app = await openLeads(many(30));
    await rowsShown(25);
    await user.selectOptions(statusFilter(), "Working");
    fireEvent.change(within(filters()).getByLabelText("Received from"), { target: { value: "2026-12-01" } });
    await user.click(show());
    await waitFor(() => {
      expect(lastQuery(app)).toMatchObject({ status: "Working" });
    });
    const said = [
      ...app.locations,
      ...app.states.map((state) => JSON.stringify(state ?? null)),
      document.title,
      ...Array.from({ length: sessionStorage.length }, (_, i) => `${sessionStorage.key(i) ?? ""}=${sessionStorage.getItem(sessionStorage.key(i) ?? "") ?? ""}`),
      ...Array.from({ length: localStorage.length }, (_, i) => `${localStorage.key(i) ?? ""}=${localStorage.getItem(localStorage.key(i) ?? "") ?? ""}`),
      ...calls.flatMap((spy) => spy.mock.calls.flat().map((arg) => String(arg))),
    ];
    expect(said.filter((text) => /Working|2026-12-01|Jordan|Sample/i.test(text))).toEqual([]);
    expect(app.locations.every((location) => !location.includes("?"))).toBe(true);
    expect(document.title).toBe("Leads · DealerDynamo");
  });

  it("New_lead_is_offered_for_lead_write_at_any_store", async () => {
    const readOnly = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", roles: ["Bdc"], permissions: ["lead.read", "customer.read"] });
    await openLeads(many(1, { rooftopId: crmStoreIds.harbor }), { stores: [readOnly, bay] });
    await user().selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    await rowsShown(1);
    expect(screen.getByRole("link", { name: "New lead" })).toHaveAttribute("href", "/crm/leads/new");
  });

  it("New_lead_is_not_offered_without_lead_write", async () => {
    const readOnly = crmStore({ ...exampleStore, roles: ["Bdc"], permissions: ["lead.read", "customer.read"] });
    await openLeads(many(1), { stores: [readOnly] });
    await rowsShown(1);
    expect(screen.queryByRole("link", { name: "New lead" })).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("A_404_reads_me_again_and_says_so", async () => {
    const app = renderCrmArea("/crm/leads", { crm: { leads: { leads: many(1), refuse: { listLeads: { status: 404, slug: "not-found", times: 1 } } } } });
    expect(await screen.findByText("You no longer have access to the leads at Example Motors.")).toBeInTheDocument();
    await waitFor(() => {
      expect(app.account.requests.filter((r) => r.path === "/api/me").length).toBeGreaterThanOrEqual(2);
    });
  });

  // Task 14 review m6: once per store, not once per visit.
  it("A_404_at_a_second_store_reads_me_again_too", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm/leads", {
      stores: [harbor, bay],
      crm: { leads: { leads: many(1), refuse: { listLeads: { status: 404, slug: "not-found", times: 2 } } } },
    });
    const meReads = () => app.account.requests.filter((r) => r.path === "/api/me").length;
    await screen.findByText(/^You no longer have access to the leads at /);
    await waitFor(() => {
      expect(meReads()).toBeGreaterThanOrEqual(2);
    });
    await appSettled();
    const before = meReads();
    const other = screen.getByRole<HTMLSelectElement>("combobox", { name: "Store" }).value.toLowerCase() === crmStoreIds.harbor.toLowerCase() ? "Bay Motors" : "Harbor Motors";
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), other);
    await screen.findByText(`You no longer have access to the leads at ${other}.`);
    await waitFor(() => {
      expect(meReads()).toBe(before + 1);
    });
  });

  it("A_push_for_this_store_reads_the_list_again", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const app = await openLeads(many(1));
      await rowsShown(1);
      await waitFor(() => {
        expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
      });
      app.crm.state.leads.leads.unshift(listedLead(9, { receivedAt: "2026-12-18T14:59:00Z" }));
      act(() => {
        fakeRealtime().emitCrm("notify", "crm.lead.created", { leadId: listedLead(9).id, customerId: listedLead(9).customerId, rooftopId: storeKey });
      });
      await act(async () => {
        await vi.advanceTimersByTimeAsync(5000);
      });
      await rowsShown(2);
      expect(within(bodyRows()[0] as HTMLElement).getByRole("rowheader")).toHaveTextContent(listedLead(9).customerDisplayName ?? "");
    } finally {
      vi.useRealTimers();
    }
  });

  // Task 15 review I2: a kept page that is now past the end.
  it("A_kept_page_past_the_end_moves_back_to_the_last_page", async () => {
    const user = userEvent.setup();
    const app = await openLeads(many(26));
    await rowsShown(25);
    await user.click(within(pager()).getByRole("button", { name: "Next" }));
    await rowsShown(1);
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    // A lead leaves the store's list meanwhile (the stored list really changes).
    app.crm.state.leads.leads.splice(0, 1);
    await user.click(within(menu()).getByRole("link", { name: "Leads" }));
    await screen.findByRole("heading", { level: 1, name: "Leads" });
    await rowsShown(25);
    expect(listReads(app).map((r) => r.query["page"]).slice(-2)).toEqual(["2", "1"]);
    expect(statusLine()).toHaveTextContent("25 leads");
  });
});

/** A test-only button that reads who is signed in again (as the app does after a 401 or a refusal). */
function ReadMeAgain() {
  const auth = useAuth();
  return (
    <button
      type="button"
      onClick={() => {
        void auth.refresh();
      }}
    >
      Test: read who I am again
    </button>
  );
}

function user() {
  return userEvent.setup();
}
