import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaOptions } from "../../../test/crmArea";
import {
  avery,
  bay,
  bayManager,
  bayReadOnly,
  customerIdOf,
  harbor,
  harborManager,
  harborReadOnly,
  leadIdOf,
  me,
  morgan,
  opportunityIdOf,
  pageTask,
  riley,
  taskWorld,
  storageText,
  type TaskWorld,
} from "../../../test/crmTasks";
import { crmStore, crmStoreIds } from "../../../test/fixtures/crm";
import { customer360 } from "../../../test/fixtures/crmCustomers";
import type { WorkState } from "../../../test/fixtures/crmWork";
import { appSettled } from "../../../test/settled";
import { ReadMeAgain } from "../../../test/ReadMeAgain";
import { crmKeys } from "../crmKeys";

/**
 * The Tasks page (design 5.2 screen 8, `/crm/tasks`): the person's tasks across stores (the store selector does not apply), grouped
 * by when they are due on the selected store's clock, with Complete, Cancel and Reassign shown only where the server would take them at
 * the task's own store. The clock reads 10:00 AM Eastern on 18 Dec 2026. Every value is made up.
 */
type App = ReturnType<typeof renderCrmArea>;

async function openTasks(world: TaskWorld, options: CrmAreaOptions = {}, work: Partial<WorkState> = {}, route = "/crm/tasks") {
  const crm = taskWorld(world);
  const app = renderCrmArea(route, { stores: [harbor], ...options, crm: { ...crm, ...options.crm, work: { ...crm.work, ...work } } });
  expect(await screen.findByRole("heading", { level: 1, name: "Tasks" })).toBeInTheDocument();
  return app;
}

const requestsOf = (app: App, operation: string) => app.crm.workRequests.filter((r) => r.operation === operation);
const lastList = (app: App) => requestsOf(app, "listTasks").at(-1)?.query;
const leadReads = (app: App) => app.crm.leadRequests.filter((r) => r.operation === "getLead" || r.operation === "getOpportunity");
const statusLine = () => screen.getByTestId("tasks-status");
const filters = () => screen.getByRole("form", { name: "Filter tasks" });
const statusFilter = () => within(filters()).getByRole("combobox", { name: "Status" });
const dueFilter = () => within(filters()).getByRole("combobox", { name: "Due" });
const whoseFilter = () => within(filters()).queryByRole("combobox", { name: "Whose tasks" });
const show = () => within(filters()).getByRole("button", { name: "Show tasks" });
const dialog = () => screen.getByRole("dialog");
const titleOf = (n: number) => `Made-up task ${String(n)}`;
const row = (n: number) => screen.getByRole("heading", { level: 3, name: titleOf(n) }).closest("li") as HTMLElement;
const buttonsOf = (n: number) => within(row(n)).queryAllByRole("button").map((b) => b.textContent);

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

async function rowsShown(count: number) {
  await waitFor(() => {
    expect(screen.queryAllByRole("heading", { level: 3 })).toHaveLength(count);
  });
}

describe("TasksPage", () => {
  it("Loading_shows_a_status", async () => {
    const crm = taskWorld({ tasks: [pageTask(1)] });
    const app = renderCrmArea("/crm/tasks", { stores: [harbor], crm });
    const held = app.crm.hold("GET", "/api/tasks");
    await screen.findByRole("heading", { level: 1, name: "Tasks" });
    await held.arrived;
    expect(screen.getByRole("status", { name: "Loading the tasks" })).toBeInTheDocument();
    // The list read is held, so the app is not settled: axe the loading state as it is.
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    await rowsShown(1);
  });

  it("Failed_says_so_and_Try_again_reads_again", async () => {
    const user = userEvent.setup();
    await openTasks({ tasks: [pageTask(1)] }, {}, { refuse: { listTasks: { status: 403, slug: "forbidden", times: 1 } } });
    expect(await screen.findByRole("heading", { name: "The tasks could not be loaded" })).toBeInTheDocument();
    await noAxeViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    await rowsShown(1);
  });

  it("A_salesperson_sees_only_their_tasks_says_so_and_has_no_picker", async () => {
    const app = await openTasks({ tasks: [pageTask(1), pageTask(2, { assignedUserId: morgan.userId, assignedUserDisplayName: morgan.displayName })] });
    await rowsShown(1);
    expect(screen.getByText("Only your tasks are listed.")).toBeInTheDocument();
    expect(whoseFilter()).not.toBeInTheDocument();
    expect(lastList(app)).toEqual({ assignedTo: "me", status: "Open", page: "1", pageSize: "25" });
    expect(statusLine()).toHaveTextContent("1 task");
    await noAxeViolations();
  });

  it("Empty_says_You_have_no_open_tasks", async () => {
    await openTasks({ tasks: [] });
    expect(await screen.findByText("You have no open tasks.")).toBeInTheDocument();
    expect(statusLine()).toHaveTextContent("");
    await noAxeViolations();
  });

  it("Open_tasks_are_grouped_overdue_today_later_and_no_due_date_on_the_store_s_clock", async () => {
    await openTasks({
      tasks: [
        pageTask(1, { dueAt: "2026-12-17T21:00:00Z", priority: "High" }),
        pageTask(2, { dueAt: "2026-12-18T21:00:00Z", type: "Sms" }),
        pageTask(3, { dueAt: "2026-12-20T14:00:00Z" }),
        pageTask(4, { dueAt: null }),
      ],
    });
    await rowsShown(4);
    const group = (name: string) => screen.getByRole("list", { name: `Tasks: ${name}` });
    expect(within(group("Overdue")).getByRole("heading", { level: 3 })).toHaveTextContent(titleOf(1));
    expect(row(1)).toHaveTextContent("Overdue: due 17 Dec 2026, 4:00 PM");
    expect(row(1)).toHaveTextContent("High priority");
    expect(within(group("Today")).getByRole("heading", { level: 3 })).toHaveTextContent(titleOf(2));
    expect(row(2)).toHaveTextContent("Due today at 4:00 PM");
    expect(row(2)).toHaveTextContent("Text");
    expect(within(group("Later")).getByRole("heading", { level: 3 })).toHaveTextContent(titleOf(3));
    expect(row(3)).toHaveTextContent("Due 20 Dec 2026, 9:00 AM");
    expect(within(group("No due date")).getByRole("heading", { level: 3 })).toHaveTextContent(titleOf(4));
    expect(screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent)).toEqual(["Overdue", "Today", "Later", "No due date"]);
    expect(screen.getByText("Soonest due first.")).toBeInTheDocument();
    // The customer: a task on the customer alone opens the customer page, by id only.
    expect(within(row(1)).getByRole("link", { name: "Jordan Sample" })).toHaveAttribute("href", `/crm/customers/${customerIdOf(1)}`);
    await noAxeViolations();
  });

  it("A_Pacific_viewer_reads_due_times_on_the_store_s_clock_with_the_zone_line", async () => {
    await openTasks({ tasks: [pageTask(1, { dueAt: "2026-12-18T21:00:00Z" })] }, { viewerZone: "America/Los_Angeles" });
    await rowsShown(1);
    expect(screen.getByText("Times are in Eastern Time, the store's time zone.")).toBeInTheDocument();
    expect(row(1)).toHaveTextContent("Due today at 4:00 PM");
  });

  it("A_lead_task_opens_the_lead_page_by_id", async () => {
    await openTasks({ tasks: [pageTask(1, { leadId: leadIdOf(1) })], leads: { 1: crmStoreIds.harbor } });
    await rowsShown(1);
    expect(within(row(1)).getByRole("link", { name: "Jordan Sample" })).toHaveAttribute("href", `/crm/leads/${leadIdOf(1)}`);
  });

  it("The_status_filter_lists_completed_tasks_with_when_and_no_actions", async () => {
    const user = userEvent.setup();
    const app = await openTasks({ tasks: [pageTask(1), pageTask(2, { status: "Completed", completedAt: "2026-12-18T14:15:00Z" })] });
    await rowsShown(1);
    await user.selectOptions(statusFilter(), "Completed");
    expect(lastList(app)).toMatchObject({ status: "Open" });
    await user.click(show());
    await rowsShown(1);
    expect(lastList(app)).toEqual({ assignedTo: "me", status: "Completed", page: "1", pageSize: "25" });
    expect(row(2)).toHaveTextContent("Completed 18 Dec 2026, 9:15 AM");
    expect(buttonsOf(2)).toEqual([]);
    expect(screen.getByRole("list", { name: "Tasks" })).toBeInTheDocument();
    await noAxeViolations();
  });

  it("Rows_of_other_filters_are_not_shown_while_a_new_list_loads", async () => {
    const user = userEvent.setup();
    const app = await openTasks({ tasks: [pageTask(1), pageTask(2)] });
    await rowsShown(2);
    await user.selectOptions(statusFilter(), "Completed");
    const held = app.crm.hold("GET", "/api/tasks");
    await user.click(show());
    await held.arrived;
    expect(screen.queryAllByRole("heading", { level: 3 })).toEqual([]);
    expect(screen.getByRole("status", { name: "Loading the tasks" })).toBeInTheDocument();
    expect(statusLine()).toHaveTextContent("");
    held.release();
    expect(await screen.findByText("You have no completed tasks.")).toBeInTheDocument();
  });

  it("The_due_filter_sends_dueBefore_at_the_store_day_s_end_or_start", async () => {
    const user = userEvent.setup();
    const app = await openTasks({ tasks: [pageTask(1)] });
    await rowsShown(1);
    await user.selectOptions(dueFilter(), "Today or overdue");
    await user.click(show());
    await waitFor(() => {
      expect(lastList(app)).toEqual({ assignedTo: "me", status: "Open", dueBefore: "2026-12-19T05:00:00.000Z", page: "1", pageSize: "25" });
    });
    await user.selectOptions(dueFilter(), "Overdue");
    await user.click(show());
    await waitFor(() => {
      expect(lastList(app)).toMatchObject({ dueBefore: "2026-12-18T05:00:00.000Z" });
    });
    expect(await screen.findByText("No tasks match these filters.")).toBeInTheDocument();
    await user.click(within(filters()).getByRole("button", { name: "Clear filters" }));
    await rowsShown(1);
    expect(dueFilter()).toHaveValue("");
    expect(statusFilter()).toHaveFocus();
  });

  it("My_day_s_link_lists_my_open_tasks_due_today_or_overdue_then_the_address_is_plain", async () => {
    const app = await openTasks({ tasks: [pageTask(1)] }, {}, {}, "/crm/tasks?due=today");
    await rowsShown(1);
    expect(requestsOf(app, "listTasks")[0]?.query).toEqual({ assignedTo: "me", status: "Open", dueBefore: "2026-12-19T05:00:00.000Z", page: "1", pageSize: "25" });
    expect(dueFilter()).toHaveValue("todayOrOverdue");
    await waitFor(() => {
      expect(app.location()).toBe("/crm/tasks");
    });
  });

  it("An_address_with_other_values_is_cleaned_and_never_names_a_person", async () => {
    const app = await openTasks({ tasks: [pageTask(1)] }, { stores: [harborManager] }, {}, `/crm/tasks?whose=${morgan.userId}&status=Completed&page=2`);
    await rowsShown(1);
    expect(requestsOf(app, "listTasks").map((r) => r.query)).toEqual([{ assignedTo: "me", status: "Open", page: "1", pageSize: "25" }]);
    await waitFor(() => {
      expect(app.location()).toBe("/crm/tasks");
    });
  });

  it("Filters_and_page_are_kept_on_the_way_back_and_never_reach_the_address_storage_or_history", async () => {
    const user = userEvent.setup();
    const tasks = Array.from({ length: 30 }, (_, i) => pageTask(i + 1, { dueAt: new Date(Date.parse("2026-12-18T21:00:00Z") + i * 60_000).toISOString() }));
    const app = await openTasks({ tasks });
    await rowsShown(25);
    await user.selectOptions(dueFilter(), "Today or overdue");
    await user.click(show());
    await rowsShown(25);
    await user.click(within(screen.getByRole("navigation", { name: "Task pages" })).getByRole("button", { name: "Next" }));
    await rowsShown(5);
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    await user.click(within(menu()).getByRole("link", { name: "Tasks" }));
    await screen.findByRole("heading", { level: 1, name: "Tasks" });
    await rowsShown(5);
    expect(dueFilter()).toHaveValue("todayOrOverdue");
    expect(lastList(app)).toMatchObject({ page: "2", dueBefore: "2026-12-19T05:00:00.000Z" });
    const kept = [...app.locations, JSON.stringify(window.history.state), storageText(sessionStorage), storageText(localStorage)];
    expect(kept.filter((text) => /todayOrOverdue|dueBefore|page=|Made-up/.test(text))).toEqual([]);
  });

  it("Kept_filters_are_forgotten_when_someone_else_signs_in", async () => {
    const user = userEvent.setup();
    const app = await openTasks({ tasks: [pageTask(1)] }, { extra: <ReadMeAgain /> });
    await rowsShown(1);
    await user.selectOptions(statusFilter(), "Completed");
    await user.click(show());
    await screen.findByText("You have no completed tasks.");
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    app.account.state.userId = "00000000-0000-4000-8000-0000000000b2";
    await user.click(screen.getByRole("button", { name: "Test: read who I am again" }));
    await waitFor(() => {
      expect(app.account.requests.filter((r) => r.path === "/api/me").length).toBeGreaterThanOrEqual(2);
    });
    await appSettled();
    await user.click(within(menu()).getByRole("link", { name: "Tasks" }));
    await screen.findByRole("heading", { level: 1, name: "Tasks" });
    expect(statusFilter()).toHaveValue("Open");
    await waitFor(() => {
      expect(lastList(app)).toMatchObject({ status: "Open" });
    });
  });

  it("A_manager_picks_Morgan_and_the_line_names_the_stores_where_they_assign", async () => {
    const user = userEvent.setup();
    const theirs = { assignedUserId: morgan.userId, assignedUserDisplayName: morgan.displayName };
    const app = await openTasks(
      { tasks: [pageTask(1), pageTask(2, { ...theirs, leadId: leadIdOf(2) }), pageTask(3, theirs)], leads: { 2: crmStoreIds.harbor }, people: { [crmStoreIds.harbor]: [me, morgan] } },
      { stores: [harborManager, bay] },
    );
    await rowsShown(1);
    expect(screen.getByText("Your tasks.")).toBeInTheDocument();
    const whose = whoseFilter() as HTMLElement;
    await waitFor(() => {
      expect(within(whose).getAllByRole("option").map((o) => o.textContent)).toEqual(["My tasks", "Morgan Example"]);
    });
    await user.selectOptions(whose, "Morgan Example");
    await user.click(show());
    await rowsShown(2);
    expect(lastList(app)).toEqual({ assignedTo: morgan.userId, status: "Open", page: "1", pageSize: "25" });
    expect(screen.getByText("Morgan Example's tasks at Harbor Motors, and their tasks linked only to a customer.")).toBeInTheDocument();
    expect(buttonsOf(2)).toEqual(["Complete", "Cancel task", "Reassign"]);
    expect(buttonsOf(3)).toEqual(["Complete", "Cancel task", "Reassign"]);
    await noAxeViolations();
  });

  it("The_picker_lists_people_from_every_store_where_the_person_assigns_once", async () => {
    await openTasks({ tasks: [], people: { [crmStoreIds.harbor]: [me, morgan], [crmStoreIds.bay]: [morgan, riley, me] } }, { stores: [harborManager, bayManager] });
    const whose = whoseFilter() as HTMLElement;
    await waitFor(() => {
      expect(within(whose).getAllByRole("option").map((o) => o.textContent)).toEqual(["My tasks", "Morgan Example", "Riley Example"]);
    });
  });

  it("Someone_else_s_empty_list_says_so", async () => {
    const user = userEvent.setup();
    await openTasks({ tasks: [], people: { [crmStoreIds.harbor]: [me, morgan] } }, { stores: [harborManager] });
    const whose = whoseFilter() as HTMLElement;
    await waitFor(() => {
      expect(within(whose).getAllByRole("option")).toHaveLength(2);
    });
    await user.selectOptions(whose, "Morgan Example");
    await user.click(show());
    expect(await screen.findByText("Morgan Example has no tasks here that you can see.")).toBeInTheDocument();
    expect(screen.queryByText("You have no open tasks.")).not.toBeInTheDocument();
  });

  it("A_single_store_salesperson_s_lead_tasks_need_no_store_read", async () => {
    const app = await openTasks({ tasks: [pageTask(1, { leadId: leadIdOf(1) }), pageTask(2, { leadId: leadIdOf(2) })], leads: { 1: crmStoreIds.harbor, 2: crmStoreIds.harbor } });
    await rowsShown(2);
    expect(buttonsOf(1)).toEqual(["Complete", "Cancel task"]);
    await appSettled();
    expect(leadReads(app)).toEqual([]);
  });

  it("Two_stores_read_only_at_Bay_controls_follow_each_task_s_own_store", async () => {
    const app = await openTasks(
      {
        tasks: [
          pageTask(1, { leadId: leadIdOf(1) }),
          pageTask(2, { leadId: leadIdOf(2) }),
          pageTask(3),
          pageTask(4, { leadId: null, opportunityId: opportunityIdOf(4) }),
        ],
        leads: { 1: crmStoreIds.harbor, 2: crmStoreIds.bay },
        opportunities: { 4: crmStoreIds.bay },
      },
      { stores: [harbor, bayReadOnly] },
    );
    await rowsShown(4);
    await waitFor(() => {
      expect(buttonsOf(1)).toEqual(["Complete", "Cancel task"]);
    });
    await appSettled();
    expect(buttonsOf(2)).toEqual([]);
    expect(buttonsOf(3)).toEqual(["Complete", "Cancel task"]);
    expect(buttonsOf(4)).toEqual([]);
    expect(leadReads(app).map((r) => r.path).sort()).toEqual([`/api/leads/${leadIdOf(1)}`, `/api/leads/${leadIdOf(2)}`, `/api/opportunities/${opportunityIdOf(4)}`].sort());
    expect(screen.queryByText("You can see your tasks but not change them.")).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("A_task_whose_store_cannot_be_read_shows_no_controls", async () => {
    const crm = taskWorld({ tasks: [pageTask(1, { leadId: leadIdOf(1) }), pageTask(2, { leadId: leadIdOf(2) })], leads: { 1: crmStoreIds.harbor, 2: crmStoreIds.harbor } });
    // Lead 2 is gone from where it is read (deleted a moment ago): its store is unknown.
    crm.leads = { ...crm.leads, leads: (crm.leads?.leads ?? []).filter((l) => l.id !== leadIdOf(2)) };
    renderCrmArea("/crm/tasks", { stores: [harbor, bayReadOnly], crm });
    await screen.findByRole("heading", { level: 1, name: "Tasks" });
    await rowsShown(2);
    await waitFor(() => {
      expect(buttonsOf(1)).toEqual(["Complete", "Cancel task"]);
    });
    await appSettled();
    expect(buttonsOf(2)).toEqual([]);
  });

  it("A_lead_read_only_person_sees_their_tasks_with_no_Add_task_Complete_Cancel_or_reassign", async () => {
    await openTasks({ tasks: [pageTask(1), pageTask(2, { leadId: leadIdOf(2) })], leads: { 2: crmStoreIds.harbor } }, { stores: [harborReadOnly] });
    await rowsShown(2);
    await appSettled();
    expect(screen.getByText("You can see your tasks but not change them.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Add task" })).not.toBeInTheDocument();
    expect(buttonsOf(1)).toEqual([]);
    expect(buttonsOf(2)).toEqual([]);
    await noAxeViolations();
  });

  it("Complete_sends_If_Match_reads_the_lists_and_every_My_day_again_and_focuses_the_next_task_s_action", async () => {
    const user = userEvent.setup();
    const app = await openTasks({ tasks: [pageTask(1), pageTask(2)] });
    await rowsShown(2);
    const elsewhere = crmKeys.myDay(crmStore({ rooftopId: "00000000-0000-4000-8000-0000000000d9", name: "Elsewhere Motors" }).rooftopId);
    app.queryClient.setQueryData(elsewhere, { seeded: true });
    await user.click(within(row(1)).getByRole("button", { name: "Complete" }));
    expect(dialog()).toHaveAccessibleName("Complete this task");
    await user.click(within(dialog()).getByRole("button", { name: "Complete" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "completeTask")[0]?.ifMatch).toBe(`"${pageTask(1).rowVersion}"`);
    await rowsShown(1);
    expect(app.queryClient.getQueryState(elsewhere)?.isInvalidated).toBe(true);
    await waitFor(() => {
      expect(within(row(2)).getByRole("button", { name: "Complete" })).toHaveFocus();
    });
  });

  it("Cancelling_the_last_task_moves_focus_to_the_page_heading", async () => {
    const user = userEvent.setup();
    await openTasks({ tasks: [pageTask(1)] });
    await rowsShown(1);
    await user.click(within(row(1)).getByRole("button", { name: "Cancel task" }));
    await user.click(within(dialog()).getByRole("button", { name: "Cancel task" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(await screen.findByText("You have no open tasks.")).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1, name: "Tasks" })).toHaveFocus();
    });
  });

  it("Add_task_after_a_customer_search_links_the_customer_and_returns_focus", async () => {
    const user = userEvent.setup();
    const app = await openTasks({ tasks: [], customers: [customer360(1)] });
    await user.click(screen.getByRole("button", { name: "Add task" }));
    expect(dialog()).toHaveAccessibleName("Add a task: choose the customer");
    await user.type(within(dialog()).getByRole("searchbox", { name: "Find the customer" }), "Sample");
    await user.click(within(dialog()).getByRole("button", { name: "Search" }));
    await noAxeViolations();
    await user.click(await within(dialog()).findByRole("button", { name: /Jordan Sample/ }));
    await waitFor(() => {
      expect(dialog()).toHaveAccessibleName("Add a task");
    });
    expect(dialog()).toHaveTextContent("For Jordan Sample");
    await user.type(within(dialog()).getByRole("textbox", { name: /^Title/ }), "Call about the trade-in");
    await user.click(within(dialog()).getByRole("button", { name: "Add task" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "createTask").map((r) => r.body)).toEqual([
      { title: "Call about the trade-in", type: "Call", priority: "Normal", dueAt: "2026-12-18T22:00:00.000Z", customerId: customerIdOf(1) },
    ]);
    expect(await screen.findByRole("heading", { level: 3, name: "Call about the trade-in" })).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Add task" })).toHaveFocus();
    });
  });

  it("Closing_the_customer_search_returns_focus_to_Add_task", async () => {
    const user = userEvent.setup();
    await openTasks({ tasks: [] });
    await user.click(screen.getByRole("button", { name: "Add task" }));
    await user.click(within(dialog()).getByRole("button", { name: "Cancel" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(screen.getByRole("button", { name: "Add task" })).toHaveFocus();
  });

  it("No_Add_task_without_customer_read_to_find_the_customer", async () => {
    await openTasks({ tasks: [pageTask(1)] }, { stores: [crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", permissions: ["lead.read", "lead.write"] })] });
    await rowsShown(1);
    expect(screen.queryByRole("button", { name: "Add task" })).not.toBeInTheDocument();
    // Without customer.read the customer is named but not linked.
    expect(within(row(1)).queryByRole("link")).not.toBeInTheDocument();
    expect(row(1)).toHaveTextContent("Jordan Sample");
  });

  it("A_customer_with_no_name_reads_Customer_with_no_name", async () => {
    await openTasks({ tasks: [pageTask(1, { customerDisplayName: null })] });
    await rowsShown(1);
    expect(row(1)).toHaveTextContent("Customer with no name");
  });

  it("The_title_never_reaches_a_toast_announcement_console_key_storage_or_the_address", async () => {
    const user = userEvent.setup();
    const calls = (["log", "info", "warn", "error", "debug"] as const).map((name) => vi.spyOn(console, name));
    const app = await openTasks({ tasks: [pageTask(1, { title: "Ring about the teal wagon 4417" }), pageTask(2)] });
    await rowsShown(2);
    await user.click(within(screen.getByRole("heading", { level: 3, name: "Ring about the teal wagon 4417" }).closest("li") as HTMLElement).getByRole("button", { name: "Complete" }));
    await user.type(within(dialog()).getByRole("textbox", { name: "Outcome (optional)" }), "Left a message 4418");
    await user.click(within(dialog()).getByRole("button", { name: "Complete" }));
    await rowsShown(1);
    const said = [
      ...app.locations,
      JSON.stringify(window.history.state),
      storageText(sessionStorage),
      storageText(localStorage),
      JSON.stringify(app.queryClient.getQueryCache().getAll().map((q) => q.queryKey)),
      ...screen.queryAllByRole("status").map((s) => s.textContent),
      ...screen.queryAllByRole("alert").map((s) => s.textContent),
      ...calls.flatMap((spy) => spy.mock.calls.map((args) => JSON.stringify(args))),
    ];
    expect(said.filter((text) => /4417|4418/.test(text))).toEqual([]);
    expect(await screen.findAllByText("Task completed.")).not.toHaveLength(0);
  });

  describe("Reassign", () => {
    const managerWorld = (overrides: Partial<TaskWorld> = {}): TaskWorld => ({
      tasks: [pageTask(1, { leadId: leadIdOf(1) }), pageTask(2)],
      leads: { 1: crmStoreIds.harbor },
      people: { [crmStoreIds.harbor]: [me, morgan, riley] },
      ...overrides,
    });
    const picker = () => within(dialog()).getByRole("combobox", { name: /^Assigned to/ });

    async function openReassign(user: ReturnType<typeof userEvent.setup>, n = 1) {
      await user.click(within(row(n)).getByRole("button", { name: "Reassign" }));
      expect(dialog()).toHaveAccessibleName("Reassign task");
      await waitFor(() => {
        expect(within(picker()).getAllByRole("option").length).toBeGreaterThan(1);
      });
    }

    it("Reassign_lists_the_task_store_s_people_and_sends_the_person_with_If_Match", async () => {
      const user = userEvent.setup();
      const app = await openTasks(managerWorld(), { stores: [harborManager] });
      await rowsShown(2);
      const elsewhere = crmKeys.myDay("00000000-0000-4000-8000-0000000000d9");
      app.queryClient.setQueryData(elsewhere, { seeded: true });
      await openReassign(user);
      expect(within(picker()).getAllByRole("option").map((o) => o.textContent)).toEqual(["Dana Example (you)", "Morgan Example", "Riley Example"]);
      expect(picker()).toHaveValue(me.userId);
      expect(dialog()).toHaveTextContent("Only the task moves. Its lead stays with whoever has it.");
      await noAxeViolations();
      await user.selectOptions(picker(), "Morgan Example");
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      await waitFor(() => {
        expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      });
      expect(requestsOf(app, "assignTask").map((r) => [r.path, r.body, r.ifMatch])).toEqual([
        [`/api/tasks/${pageTask(1).id}/assign`, { userId: morgan.userId }, `"${pageTask(1).rowVersion}"`],
      ]);
      expect(app.crm.state.work.tasks[0]?.assignedUserId).toBe(morgan.userId);
      expect(await screen.findAllByText("Task reassigned.")).not.toHaveLength(0);
      // The task is no longer mine: it leaves my list, and focus goes to the next task's first action.
      await rowsShown(1);
      await waitFor(() => {
        expect(within(row(2)).getByRole("button", { name: "Complete" })).toHaveFocus();
      });
      expect(app.queryClient.getQueryState(elsewhere)?.isInvalidated).toBe(true);
    });

    it("A_task_on_the_customer_alone_offers_the_people_of_every_store_where_the_person_assigns", async () => {
      const user = userEvent.setup();
      await openTasks(managerWorld({ people: { [crmStoreIds.harbor]: [me, morgan], [crmStoreIds.bay]: [me, riley] } }), { stores: [harborManager, bayManager] });
      await rowsShown(2);
      await openReassign(user, 2);
      expect(within(picker()).getAllByRole("option").map((o) => o.textContent)).toEqual(["Dana Example (you)", "Morgan Example", "Riley Example"]);
    });

    it("Someone_else_s_lead_task_at_another_store_reads_its_store_then_lists_that_store_s_people", async () => {
      const user = userEvent.setup();
      const theirs = { assignedUserId: morgan.userId, assignedUserDisplayName: morgan.displayName };
      const app = await openTasks(
        // Lead 1 is at Harbor Motors, which is not the first of the person's stores by name (Bay Motors is).
        { tasks: [pageTask(1, { ...theirs, leadId: leadIdOf(1) })], leads: { 1: crmStoreIds.harbor }, people: { [crmStoreIds.harbor]: [me, morgan], [crmStoreIds.bay]: [morgan, avery] } },
        { stores: [harborManager, bayManager] },
      );
      const whose = whoseFilter() as HTMLElement;
      await waitFor(() => {
        expect(within(whose).getAllByRole("option").length).toBeGreaterThan(1);
      });
      await user.selectOptions(whose, "Morgan Example");
      await user.click(show());
      await rowsShown(1);
      await openReassign(user);
      expect(leadReads(app).map((r) => r.path)).toEqual([`/api/leads/${leadIdOf(1)}`]);
      expect(within(picker()).getAllByRole("option").map((o) => o.textContent)).toEqual(["Dana Example (you)", "Morgan Example"]);
    });

    it("The_same_person_sends_nothing", async () => {
      const user = userEvent.setup();
      const app = await openTasks(managerWorld(), { stores: [harborManager] });
      await rowsShown(2);
      await openReassign(user);
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      expect(within(dialog()).getByText("They already have this task. Choose someone else.")).toBeInTheDocument();
      expect(picker()).toHaveFocus();
      expect(requestsOf(app, "assignTask")).toEqual([]);
      await noAxeViolations();
    });

    it("A_stale_reassign_keeps_the_choice_and_after_Reload_shows_the_colleague_s_person_then_sends_mine", async () => {
      const user = userEvent.setup();
      const app = await openTasks(managerWorld(), { stores: [harborManager] });
      await rowsShown(2);
      await openReassign(user);
      await user.selectOptions(picker(), "Morgan Example");
      // A colleague gives the task to Riley meanwhile: the stored row really changes.
      const stored = app.crm.state.work.tasks[0];
      if (stored === undefined) throw new Error("No stored task.");
      Object.assign(stored, { assignedUserId: riley.userId, assignedUserDisplayName: riley.displayName, rowVersion: "AAAAAAAAZZE=" });
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      const alert = await within(dialog()).findByRole("alert");
      expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
      expect(picker()).toHaveValue(morgan.userId);
      await noAxeViolations();
      await user.click(within(alert).getByRole("button", { name: "Reload" }));
      expect(await within(dialog()).findByText("Someone else gave it to Riley Example. Save gives it to the person you chose.")).toBeInTheDocument();
      expect(picker()).toHaveValue(morgan.userId);
      // m1: focus goes to the picker, which the line describes.
      await waitFor(() => {
        expect(picker()).toHaveFocus();
      });
      expect(picker()).toHaveAccessibleDescription(/Someone else gave it to Riley Example\. Save gives it to the person you chose\./);
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      await waitFor(() => {
        expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      });
      expect(requestsOf(app, "assignTask").map((r) => [r.body, r.ifMatch])).toEqual([
        [{ userId: morgan.userId }, `"${pageTask(1).rowVersion}"`],
        [{ userId: morgan.userId }, '"AAAAAAAAZZE="'],
      ]);
      expect(app.crm.state.work.tasks[0]?.assignedUserId).toBe(morgan.userId);
    });

    // Final review B Minor 5: the Reload merge reads the choice as it is when the read returns, not as it was at the click.
    it("A_choice_put_back_while_the_Reload_reads_follows_the_colleague_s_person", async () => {
      const user = userEvent.setup();
      const app = await openTasks(managerWorld(), { stores: [harborManager] });
      await rowsShown(2);
      await openReassign(user);
      await user.selectOptions(picker(), "Morgan Example");
      const stored = app.crm.state.work.tasks[0];
      if (stored === undefined) throw new Error("No stored task.");
      Object.assign(stored, { assignedUserId: riley.userId, assignedUserDisplayName: riley.displayName, rowVersion: "AAAAAAAAZZE=" });
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      const alert = await within(dialog()).findByRole("alert");
      const held = app.crm.hold("GET", `/api/tasks/${pageTask(1).id}`);
      await user.click(within(alert).getByRole("button", { name: "Reload" }));
      await held.arrived;
      // Meanwhile the person chooses back who had it when the dialog opened: their choice is untouched again.
      await user.selectOptions(picker(), "Dana Example (you)");
      held.release();
      await waitFor(() => {
        expect(picker()).toHaveValue(riley.userId);
      });
      expect(within(dialog()).queryByText(/Someone else gave it to/)).not.toBeInTheDocument();
    });

    it("Choosing_back_the_person_who_has_it_sends_nothing", async () => {
      const user = userEvent.setup();
      const app = await openTasks(managerWorld(), { stores: [harborManager] });
      await rowsShown(2);
      await openReassign(user);
      await user.selectOptions(picker(), "Riley Example");
      await user.selectOptions(picker(), "Dana Example (you)");
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      expect(within(dialog()).getByText("They already have this task. Choose someone else.")).toBeInTheDocument();
      expect(requestsOf(app, "assignTask")).toEqual([]);
    });

    it("A_reassign_after_someone_completed_it_says_it_can_no_longer_be_reassigned", async () => {
      const user = userEvent.setup();
      const app = await openTasks(managerWorld(), { stores: [harborManager] });
      await rowsShown(2);
      await openReassign(user);
      await user.selectOptions(picker(), "Morgan Example");
      const stored = app.crm.state.work.tasks[0];
      if (stored === undefined) throw new Error("No stored task.");
      Object.assign(stored, { status: "Completed", completedAt: "2026-12-18T14:50:00Z", rowVersion: "AAAAAAAAZZE=" });
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      const alert = await within(dialog()).findByRole("alert");
      await user.click(within(alert).getByRole("button", { name: "Reload" }));
      expect(await within(dialog()).findByText("This task is now completed. It can no longer be reassigned.")).toBeInTheDocument();
      expect(within(dialog()).queryByRole("button", { name: "Reassign" })).not.toBeInTheDocument();
      expect(within(dialog()).getAllByRole("button", { name: "Close" }).length).toBeGreaterThan(0);
      await noAxeViolations();
    });

    it("A_428_says_reload_in_plain_words", async () => {
      const user = userEvent.setup();
      await openTasks(managerWorld(), { stores: [harborManager] }, { refuse: { assignTask: { status: 428, slug: "precondition-required" } } });
      await rowsShown(2);
      await openReassign(user);
      await user.selectOptions(picker(), "Morgan Example");
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      const alert = await within(dialog()).findByRole("alert");
      expect(alert).toHaveTextContent("This change needs the record's current version. Reload it and try again.");
      expect(within(alert).getByRole("button", { name: "Reload" })).toBeInTheDocument();
    });

    it("A_person_who_can_no_longer_take_it_reads_the_people_again_and_focuses_the_picker", async () => {
      const user = userEvent.setup();
      const app = await openTasks(managerWorld(), { stores: [harborManager] });
      await rowsShown(2);
      await openReassign(user);
      await user.selectOptions(picker(), "Morgan Example");
      // Morgan left Harbor Motors a moment ago.
      app.crm.state.work.people[crmStoreIds.harbor.toLowerCase()] = [me, riley];
      const peopleReads = requestsOf(app, "listAssignablePeople").length;
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      expect(await within(dialog()).findByText("Morgan Example can no longer be given this task. Choose someone else.")).toBeInTheDocument();
      await waitFor(() => {
        expect(requestsOf(app, "listAssignablePeople").length).toBeGreaterThan(peopleReads);
      });
      expect(picker()).toHaveFocus();
    });

    it.each([
      { what: "500 server-error", work: { refuse: { assignTask: { status: 500, slug: "server-error" } } } },
      { what: "502 from a proxy", work: { refuse: { assignTask: { status: 502, slug: "bad-gateway", raw: true } } } },
      { what: "no answer", work: { dropOn: ["assignTask" as const] } },
    ])("An unclear reassign ($what) says we could not tell and reads the tasks again", async ({ work }) => {
      const user = userEvent.setup();
      const app = await openTasks(managerWorld(), { stores: [harborManager] }, work);
      await rowsShown(2);
      await openReassign(user);
      await user.selectOptions(picker(), "Morgan Example");
      const reads = requestsOf(app, "listTasks").length;
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      const alert = await within(dialog()).findByRole("alert");
      expect(alert).toHaveTextContent("We could not tell whether the task was reassigned.");
      expect(alert).toHaveTextContent("The tasks were read again. Check the task before you try again.");
      await waitFor(() => {
        expect(requestsOf(app, "listTasks").length).toBeGreaterThan(reads);
      });
      await noAxeViolations();
    });

    it("A_busy_server_says_it_was_not_reassigned", async () => {
      const user = userEvent.setup();
      await openTasks(managerWorld(), { stores: [harborManager] }, { refuse: { assignTask: { status: 503, slug: "service-unavailable" } } });
      await rowsShown(2);
      await openReassign(user);
      await user.selectOptions(picker(), "Morgan Example");
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      const alert = await within(dialog()).findByRole("alert");
      expect(alert).toHaveTextContent("The task was not reassigned.");
      expect(alert).toHaveTextContent("DealerDynamo is busy. Try again in a minute.");
      expect(alert).not.toHaveTextContent("We could not tell");
    });

    it("Two_clicks_in_one_moment_send_one_reassign", async () => {
      const user = userEvent.setup();
      const app = await openTasks(managerWorld(), { stores: [harborManager] });
      await rowsShown(2);
      await openReassign(user);
      await user.selectOptions(picker(), "Morgan Example");
      const save = within(dialog()).getByRole("button", { name: "Reassign" });
      act(() => {
        save.click();
        save.click();
      });
      await waitFor(() => {
        expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      });
      expect(requestsOf(app, "assignTask")).toHaveLength(1);
    });

    it("While_saving_the_buttons_stay_focusable", async () => {
      const user = userEvent.setup();
      const app = await openTasks(managerWorld(), { stores: [harborManager] });
      await rowsShown(2);
      await openReassign(user);
      await user.selectOptions(picker(), "Morgan Example");
      const held = app.crm.hold("POST", `/api/tasks/${pageTask(1).id}/assign`);
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      await held.arrived;
      const cancel = within(dialog()).getByRole("button", { name: "Cancel" });
      expect(cancel).toHaveAttribute("aria-disabled", "true");
      expect(cancel).not.toBeDisabled();
      expect(within(dialog()).getByRole("button", { name: "Reassign" })).not.toBeDisabled();
      held.release();
      await waitFor(() => {
        expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      });
    });

    it("A_task_no_longer_visible_says_so_and_leaves_only_Close", async () => {
      const user = userEvent.setup();
      const app = await openTasks(managerWorld(), { stores: [harborManager] });
      await rowsShown(2);
      await openReassign(user);
      await user.selectOptions(picker(), "Morgan Example");
      // The task was deleted a moment ago.
      app.crm.state.work.tasks.splice(0, 1);
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      expect(await within(dialog()).findByText("This task is no longer available to you.")).toBeInTheDocument();
      expect(within(dialog()).queryByRole("button", { name: "Reassign" })).not.toBeInTheDocument();
      await user.click(within(dialog()).getByRole("button", { name: "Close" }));
      await rowsShown(1);
    });

    it("The_title_never_reaches_the_reassign_toast_or_an_announcement", async () => {
      const user = userEvent.setup();
      await openTasks(managerWorld({ tasks: [pageTask(1, { leadId: leadIdOf(1), title: "Ring about the teal wagon 4417" }), pageTask(2)] }), { stores: [harborManager] });
      await rowsShown(2);
      await user.click(within(screen.getByRole("heading", { level: 3, name: "Ring about the teal wagon 4417" }).closest("li") as HTMLElement).getByRole("button", { name: "Reassign" }));
      await waitFor(() => {
        expect(within(picker()).getAllByRole("option").length).toBeGreaterThan(1);
      });
      await user.selectOptions(picker(), "Morgan Example");
      await user.click(within(dialog()).getByRole("button", { name: "Reassign" }));
      expect(await screen.findAllByText("Task reassigned.")).not.toHaveLength(0);
      const said = [...screen.queryAllByRole("status").map((s) => s.textContent), ...screen.queryAllByRole("alert").map((s) => s.textContent)];
      expect(said.filter((text) => text.includes("4417"))).toEqual([]);
    });

    it("Reassign_is_not_offered_on_my_task_at_a_store_where_I_do_not_assign", async () => {
      await openTasks(
        { tasks: [pageTask(1, { leadId: leadIdOf(1) }), pageTask(2, { leadId: leadIdOf(2) })], leads: { 1: crmStoreIds.harbor, 2: crmStoreIds.bay } },
        { stores: [harborManager, bay] },
      );
      await rowsShown(2);
      await waitFor(() => {
        expect(buttonsOf(1)).toEqual(["Complete", "Cancel task", "Reassign"]);
      });
      await appSettled();
      expect(buttonsOf(2)).toEqual(["Complete", "Cancel task"]);
    });
  });

  // Task 15 review I2.
  it("Completing_the_only_task_on_the_last_page_moves_back_to_the_page_before_and_focuses_its_last_task", async () => {
    const user = userEvent.setup();
    const tasks = Array.from({ length: 26 }, (_, i) => pageTask(i + 1, { dueAt: new Date(Date.parse("2026-12-18T21:00:00Z") + i * 60_000).toISOString() }));
    const app = await openTasks({ tasks });
    await rowsShown(25);
    await user.click(within(screen.getByRole("navigation", { name: "Task pages" })).getByRole("button", { name: "Next" }));
    await rowsShown(1);
    await user.click(within(row(26)).getByRole("button", { name: "Complete" }));
    await user.click(within(dialog()).getByRole("button", { name: "Complete" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    await rowsShown(25);
    expect(app.crm.state.work.tasks.find((t) => t.id === pageTask(26).id)?.status).toBe("Completed");
    expect(lastList(app)).toMatchObject({ page: "1" });
    expect(statusLine()).toHaveTextContent("25 tasks");
    await waitFor(() => {
      expect(within(row(25)).getByRole("button", { name: "Complete" })).toHaveFocus();
    });
    await noAxeViolations();
  });

  // Task 15 review m2.
  it("A_403_on_someone_else_s_list_reads_who_I_am_again_and_goes_back_to_my_own", async () => {
    const user = userEvent.setup();
    const app = await openTasks({ tasks: [pageTask(1)], people: { [crmStoreIds.harbor]: [me, morgan] } }, { stores: [harborManager] });
    await rowsShown(1);
    const whose = whoseFilter() as HTMLElement;
    await waitFor(() => {
      expect(within(whose).getAllByRole("option")).toHaveLength(2);
    });
    // The person lost lead.assign a moment ago: the server refuses Morgan's list, and /api/me now says so.
    app.crm.state.work.refuse.listTasks = { status: 403, slug: "forbidden", times: 1 };
    app.setStores([harbor]);
    const meReads = app.account.requests.filter((r) => r.path === "/api/me").length;
    await user.selectOptions(whose, "Morgan Example");
    await user.click(show());
    await waitFor(() => {
      expect(app.account.requests.filter((r) => r.path === "/api/me").length).toBe(meReads + 1);
    });
    expect(await screen.findByText("Only your tasks are listed.")).toBeInTheDocument();
    await rowsShown(1);
    expect(lastList(app)).toMatchObject({ assignedTo: "me" });
    expect(whoseFilter()).toBeNull();
  });

  // Task 15 review m4.
  it("The_zone_is_named_when_the_person_s_stores_are_in_more_than_one_zone", async () => {
    const bayPacific = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", timeZone: "America/Los_Angeles" });
    const user = userEvent.setup();
    await openTasks({ tasks: [pageTask(1)] }, { stores: [harbor, bayPacific] });
    await rowsShown(1);
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    // The viewer is in Eastern Time too: still named, as the Bay Motors tasks' times would otherwise be read on an unsaid clock.
    expect(await screen.findByText("Times are in Eastern Time, the time zone of Harbor Motors.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("One_zone_for_every_store_needs_no_zone_line", async () => {
    await openTasks({ tasks: [pageTask(1)] }, { stores: [harbor, bay] });
    await rowsShown(1);
    expect(screen.queryByText(/^Times are in/)).not.toBeInTheDocument();
  });

  // Task 15 review m5.
  it("The_whose_line_names_every_store_where_the_person_assigns_and_waits_for_the_people", async () => {
    const user = userEvent.setup();
    const bayAssignOnly = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", permissions: ["customer.read", "lead.assign"] });
    const app = await openTasks({ tasks: [pageTask(3, { assignedUserId: morgan.userId, assignedUserDisplayName: morgan.displayName })], people: { [crmStoreIds.harbor]: [me, morgan] } }, { stores: [harborManager, bayAssignOnly] });
    const whose = whoseFilter() as HTMLElement;
    await waitFor(() => {
      expect(within(whose).getAllByRole("option")).toHaveLength(2);
    });
    await user.selectOptions(whose, "Morgan Example");
    await user.click(show());
    expect(await screen.findByText("Morgan Example's tasks at Harbor Motors and Bay Motors, and their tasks linked only to a customer.")).toBeInTheDocument();
    // Back later with the people's answer held: nothing is said about whose tasks until it comes, never "Name unavailable".
    app.queryClient.removeQueries({ queryKey: crmKeys.people(crmStoreIds.harbor) });
    const held = app.crm.hold("GET", "/api/crm/assignable-people");
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    await user.click(within(menu()).getByRole("link", { name: "Tasks" }));
    await held.arrived;
    await rowsShown(1);
    expect(screen.queryByText(/Name unavailable/)).not.toBeInTheDocument();
    expect(screen.queryByText(/tasks at Harbor Motors/)).not.toBeInTheDocument();
    held.release();
    expect(await screen.findByText("Morgan Example's tasks at Harbor Motors and Bay Motors, and their tasks linked only to a customer.")).toBeInTheDocument();
  });

  // Task 15 review m6.
  it("A_task_s_store_is_read_once_and_not_again_on_return_or_focus", async () => {
    const user = userEvent.setup();
    const app = await openTasks({ tasks: [pageTask(2, { leadId: leadIdOf(2) })], leads: { 2: crmStoreIds.bay } }, { stores: [harbor, bayReadOnly] });
    await rowsShown(1);
    await appSettled();
    expect(leadReads(app)).toHaveLength(1);
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    await user.click(within(menu()).getByRole("link", { name: "My day" }));
    await screen.findByRole("heading", { level: 1, name: "My day" });
    await user.click(within(menu()).getByRole("link", { name: "Tasks" }));
    await rowsShown(1);
    act(() => {
      window.dispatchEvent(new Event("focus"));
    });
    await appSettled();
    expect(leadReads(app)).toHaveLength(1);
  });
});

