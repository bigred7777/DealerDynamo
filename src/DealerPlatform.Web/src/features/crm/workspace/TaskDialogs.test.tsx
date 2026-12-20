import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useParams } from "react-router";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { routePatterns } from "../../../app/paths";
import { renderCrmArea } from "../../../test/crmArea";
import { colleague, customerTask, exampleManager, leadOf, me, openWork, workspaceCustomer, workspaceCustomerId } from "../../../test/crmWorkspace";
import { appSettled } from "../../../test/settled";
import { crmKeys } from "../crmKeys";
import { storeInstant } from "../crmTime";
import { useCustomer } from "../customers/customerQueries";
import { Workspace } from "./Workspace";
import { WorkPanel } from "./WorkPanel";

const tasks = () => screen.getByRole("region", { name: "Tasks" });
const dialog = () => screen.getByRole("dialog");
const taskRow = (title: string) => within(tasks()).getByRole("heading", { level: 3, name: title }).closest("li") as HTMLElement;
type App = Awaited<ReturnType<typeof openWork>>;
const requestsOf = (app: App, operation: string) => app.crm.workRequests.filter((r) => r.operation === operation);

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

async function fillTask(user: ReturnType<typeof userEvent.setup>, title: string, day = "2026-12-18", time = "17:00") {
  await user.type(within(dialog()).getByRole("textbox", { name: /^Title/ }), title);
  fireEvent.change(within(dialog()).getByLabelText("Due day (required)"), { target: { value: day } });
  fireEvent.change(within(dialog()).getByLabelText("Due time (required)"), { target: { value: time } });
}

/** A stand-in for Task 13's lead page: the workspace for a lead of the customer, showing its tasks and appointments. */
function LeadWorkspaceStandIn() {
  const { customerId = "" } = useParams();
  const read = useCustomer(customerId);
  if (read.data === undefined) return null;
  return (
    <Workspace customer={read.data.customer} actingStoreId={leadOf(1).rooftopId} leadId={leadOf(1).id}>
      <WorkPanel />
    </Workspace>
  );
}

describe("Task dialogs", () => {
  it("localToInstant_is_storeInstant", () => {
    expect(storeInstant("2026-12-18", "17:00", "America/New_York")).toBe("2026-12-18T22:00:00.000Z");
  });

  it("Add_a_task_with_a_store_time_due", async () => {
    const user = userEvent.setup();
    const app = await openWork({ viewerZone: "America/Los_Angeles" });
    await user.click(within(tasks()).getByRole("button", { name: "Add task" }));
    expect(dialog()).toHaveAccessibleName("Add a task");
    expect(within(dialog()).queryByRole("combobox", { name: "Assigned to" })).not.toBeInTheDocument();
    expect(within(dialog()).getByLabelText("Due day (required)")).toHaveValue("2026-12-18");
    await noAxeViolations();
    await fillTask(user, "Call about the trade-in");
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: "Type" }), "Call");
    await user.selectOptions(within(dialog()).getByRole("combobox", { name: "Priority" }), "High");
    expect(dialog()).toHaveTextContent("5:00 PM, Eastern Time");
    await user.click(within(dialog()).getByRole("button", { name: "Add task" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "createTask").map((r) => r.body)).toEqual([
      { title: "Call about the trade-in", type: "Call", priority: "High", dueAt: "2026-12-18T22:00:00.000Z", customerId: workspaceCustomerId },
    ]);
    expect(await screen.findAllByText("Task added.")).not.toHaveLength(0);
    expect(await within(tasks()).findByRole("heading", { level: 3, name: "Call about the trade-in" })).toBeInTheDocument();
    expect(taskRow("Call about the trade-in")).toHaveTextContent("Due today at 5:00 PM");
    expect(within(tasks()).getByRole("button", { name: "Add task" })).toHaveFocus();
  });

  it("a task added on a customer page links to the customer, not to its open lead", async () => {
    const user = userEvent.setup();
    const app = await openWork({ customer: workspaceCustomer({ leads: [leadOf(1)] }) });
    await user.click(within(tasks()).getByRole("button", { name: "Add task" }));
    await fillTask(user, "Customer task");
    await user.click(within(dialog()).getByRole("button", { name: "Add task" }));
    await waitFor(() => {
      expect(requestsOf(app, "createTask")).toHaveLength(1);
    });
    expect(requestsOf(app, "createTask")[0]?.body).toHaveProperty("customerId", workspaceCustomerId);
    expect(requestsOf(app, "createTask")[0]?.body).not.toHaveProperty("leadId");
  });

  it("A_task_added_on_a_lead_page_links_to_the_lead_and_the_list_is_the_lead_s", async () => {
    const user = userEvent.setup();
    const customer = workspaceCustomer({ leads: [leadOf(1)] });
    const app = renderCrmArea(`/crm/customers/${customer.id}`, {
      crm: { customers: [customer], work: { tasks: [customerTask(1, { title: "On the lead", leadId: leadOf(1).id }), customerTask(2, { title: "On the customer" })] } },
      pages: { customers: [{ path: routePatterns.crmCustomer, element: <LeadWorkspaceStandIn /> }] },
    });
    expect(await screen.findByRole("heading", { level: 3, name: "On the lead" })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { level: 3, name: "On the customer" })).not.toBeInTheDocument();
    expect(app.crm.workRequests.find((r) => r.operation === "listTasks")?.query).toMatchObject({ leadId: leadOf(1).id });
    await user.click(within(tasks()).getByRole("button", { name: "Add task" }));
    await fillTask(user, "Lead task");
    await user.click(within(dialog()).getByRole("button", { name: "Add task" }));
    await waitFor(() => {
      expect(app.crm.workRequests.filter((r) => r.operation === "createTask")).toHaveLength(1);
    });
    const body = app.crm.workRequests.find((r) => r.operation === "createTask")?.body;
    expect(body).toHaveProperty("leadId", leadOf(1).id);
    expect(body).not.toHaveProperty("customerId");
  });

  it("Assigned_to_only_with_lead_assign_at_the_acting_store", async () => {
    const user = userEvent.setup();
    const app = await openWork({ stores: [exampleManager], work: { people: { [exampleManager.rooftopId.toLowerCase()]: [me, colleague] } } });
    await user.click(within(tasks()).getByRole("button", { name: "Add task" }));
    const picker = await within(dialog()).findByRole("combobox", { name: "Assigned to" });
    await waitFor(() => {
      expect(within(picker).getAllByRole("option").map((o) => o.textContent)).toEqual(["Dana Example (you)", "Morgan Example"]);
    });
    expect(picker).toHaveValue(me.userId);
    await user.selectOptions(picker, "Morgan Example");
    await fillTask(user, "For Morgan");
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Add task" }));
    await waitFor(() => {
      expect(requestsOf(app, "createTask")).toHaveLength(1);
    });
    expect(requestsOf(app, "createTask")[0]?.body).toHaveProperty("assignedUserId", colleague.userId);
  });

  it("Field_rules_refuse_before_anything_is_sent", async () => {
    const user = userEvent.setup();
    const app = await openWork();
    await user.click(within(tasks()).getByRole("button", { name: "Add task" }));
    fireEvent.change(within(dialog()).getByLabelText("Due day (required)"), { target: { value: "2026-12-17" } });
    fireEvent.change(within(dialog()).getByLabelText("Due time (required)"), { target: { value: "" } });
    await user.click(within(dialog()).getByRole("button", { name: "Add task" }));
    expect(await within(dialog()).findByText("Type a title.")).toBeInTheDocument();
    expect(within(dialog()).getByText("Pick today or a later day.")).toBeInTheDocument();
    expect(within(dialog()).getByText("Enter a whole time.")).toBeInTheDocument();
    expect(within(dialog()).getByRole("textbox", { name: /^Title/ })).toHaveFocus();
    fireEvent.change(within(dialog()).getByRole("textbox", { name: /^Title/ }), { target: { value: "T".repeat(201) } });
    fireEvent.change(within(dialog()).getByLabelText("Due day (required)"), { target: { value: "" } });
    await user.click(within(dialog()).getByRole("button", { name: "Add task" }));
    expect(await within(dialog()).findByText("Shorten the title: at most 200 characters.")).toBeInTheDocument();
    expect(within(dialog()).getByText("Enter a whole date.")).toBeInTheDocument();
    await noAxeViolations();
    expect(requestsOf(app, "createTask")).toHaveLength(0);
  });

  it("No_answer_on_add_says_we_could_not_tell_and_reads_the_tasks_again", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { dropOn: ["createTask"] } });
    const reads = requestsOf(app, "listTasks").length;
    await user.click(within(tasks()).getByRole("button", { name: "Add task" }));
    await fillTask(user, "Maybe added");
    await user.click(within(dialog()).getByRole("button", { name: "Add task" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether this was saved.");
    expect(alert).toHaveTextContent("Check the tasks before you add it again.");
    expect(within(dialog()).getByRole("textbox", { name: /^Title/ })).toHaveValue("Maybe added");
    await waitFor(() => {
      expect(requestsOf(app, "listTasks").length).toBeGreaterThan(reads);
    });
  });

  it("A_refused_assignee_asks_for_someone_else", async () => {
    const user = userEvent.setup();
    const app = await openWork({
      stores: [exampleManager],
      work: { people: { [exampleManager.rooftopId.toLowerCase()]: [me, colleague] }, refuse: { createTask: { status: 400, slug: "validation-failed", extensions: { errors: { assignedUserId: ["The user must be active and hold lead.write at the task's rooftop."] } } } } },
    });
    await user.click(within(tasks()).getByRole("button", { name: "Add task" }));
    await fillTask(user, "For Morgan");
    await user.click(within(dialog()).getByRole("button", { name: "Add task" }));
    expect(await within(dialog()).findByText("That person can no longer take tasks here. Pick someone else.")).toBeInTheDocument();
    expect(requestsOf(app, "createTask")).toHaveLength(1);
  });

  it('complete task: a stale task keeps the typed outcome, says "Someone else changed this record after you opened it." and Reload re-reads', async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { tasks: [customerTask(1, { title: "Call back" })], staleOn: ["completeTask"] } });
    await user.click(within(taskRow("Call back")).getByRole("button", { name: "Complete" }));
    expect(dialog()).toHaveAccessibleName("Complete this task");
    await user.type(within(dialog()).getByRole("textbox", { name: "Outcome (optional)" }), "Booked a test drive");
    await user.click(within(dialog()).getByRole("button", { name: "Complete" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    expect(alert).not.toHaveTextContent("Booked a test drive");
    expect(within(dialog()).getByRole("textbox", { name: "Outcome (optional)" })).toHaveValue("Booked a test drive");
    await noAxeViolations();
    const firstIfMatch = requestsOf(app, "completeTask")[0]?.ifMatch;
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(dialog()).queryByRole("alert")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "getTask")).toHaveLength(1);
    expect(within(dialog()).getByRole("textbox", { name: "Outcome (optional)" })).toHaveValue("Booked a test drive");
    await user.click(within(dialog()).getByRole("button", { name: "Complete" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    const second = requestsOf(app, "completeTask")[1];
    expect(second?.body).toEqual({ outcome: "Booked a test drive" });
    expect(second?.ifMatch).not.toBe(firstIfMatch);
    expect(second?.ifMatch).toMatch(/^"[A-Za-z0-9+/]+=*"$/);
    expect(app.crm.state.work.tasks[0]?.status).toBe("Completed");
  });

  it("Complete_sends_If_Match_from_the_row_version_writes_the_history_and_moves_focus_on", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { tasks: [customerTask(1, { title: "First" }), customerTask(2, { title: "Second", dueAt: "2026-12-19T15:00:00Z" })] } });
    // My day of another store, read earlier: a completed task leaves it, so it must be read again on the next visit.
    const elsewhere = crmKeys.myDay("00000000-0000-4000-8000-0000000000c9");
    app.queryClient.setQueryData(elsewhere, { today: "2026-12-18" });
    const version = app.crm.state.work.tasks[0]?.rowVersion ?? "";
    await user.click(within(taskRow("First")).getByRole("button", { name: "Complete" }));
    await user.click(within(dialog()).getByRole("button", { name: "Complete" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "completeTask")[0]?.ifMatch).toBe(`"${version}"`);
    expect(requestsOf(app, "completeTask")[0]?.body).toEqual({});
    expect(await screen.findAllByText("Task completed.")).not.toHaveLength(0);
    expect(within(tasks()).queryByRole("heading", { level: 3, name: "First" })).not.toBeInTheDocument();
    // Focus goes to the next task's first action.
    await waitFor(() => {
      expect(within(taskRow("Second")).getByRole("button", { name: "Complete" })).toHaveFocus();
    });
    expect(app.crm.state.messages.timeline[workspaceCustomerId.toLowerCase()]?.[0]?.kind).toBe("TaskCompleted");
    expect(app.queryClient.getQueryState(elsewhere)?.isInvalidated).toBe(true);
  });

  it("A_task_done_by_someone_else_says_so", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { tasks: [customerTask(1, { title: "Call back" })] } });
    await user.click(within(taskRow("Call back")).getByRole("button", { name: "Complete" }));
    const task = app.crm.state.work.tasks[0];
    if (task !== undefined) task.status = "Completed";
    await user.click(within(dialog()).getByRole("button", { name: "Complete" }));
    expect(await within(dialog()).findByText("This task is already completed.")).toBeInTheDocument();
    expect(within(dialog()).queryByRole("button", { name: "Complete" })).not.toBeInTheDocument();
    await user.click(within(dialog()).getByRole("button", { name: "Close" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(screen.getByRole("heading", { level: 2, name: "Tasks" })).toHaveFocus();
  });

  it("Cancel_asks_then_cancels_and_focus_goes_to_the_heading_when_none_is_left", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { tasks: [customerTask(1, { title: "Only one" })] } });
    await user.click(within(taskRow("Only one")).getByRole("button", { name: "Cancel task" }));
    expect(dialog()).toHaveAccessibleName("Cancel this task?");
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Cancel task" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "cancelTask")[0]?.ifMatch).toBe(`"${customerTask(1).rowVersion}"`);
    expect(tasks()).toHaveTextContent("You have no open tasks for this customer.");
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 2, name: "Tasks" })).toHaveFocus();
    });
  });

  it("Keep_it_changes_nothing", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { tasks: [customerTask(1, { title: "Only one" })] } });
    const cancel = within(taskRow("Only one")).getByRole("button", { name: "Cancel task" });
    await user.click(cancel);
    await user.click(within(dialog()).getByRole("button", { name: "Keep it" }));
    expect(requestsOf(app, "cancelTask")).toHaveLength(0);
    expect(cancel).toHaveFocus();
  });

  it("A_stale_cancel_offers_Reload", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { tasks: [customerTask(1, { title: "Only one" })], staleOn: ["cancelTask"] } });
    await user.click(within(taskRow("Only one")).getByRole("button", { name: "Cancel task" }));
    await user.click(within(dialog()).getByRole("button", { name: "Cancel task" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(within(dialog()).queryByRole("alert")).not.toBeInTheDocument();
    });
    await user.click(within(dialog()).getByRole("button", { name: "Cancel task" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "cancelTask")).toHaveLength(2);
  });

  it("A_task_gone_from_the_list_after_Reload_says_so", async () => {
    const user = userEvent.setup();
    const app = await openWork({ stores: [exampleManager], work: { tasks: [customerTask(1, { title: "Moving on" })], staleOn: ["completeTask"] } });
    await user.click(within(taskRow("Moving on")).getByRole("button", { name: "Complete" }));
    await user.click(within(dialog()).getByRole("button", { name: "Complete" }));
    const alert = await within(dialog()).findByRole("alert");
    app.crm.state.work.tasks = [];
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    expect(await within(dialog()).findByText("This task is not on your list any more.")).toBeInTheDocument();
    expect(within(dialog()).queryByRole("button", { name: "Complete" })).not.toBeInTheDocument();
  });
  it("A_428_is_said_in_plain_words_with_Reload", async () => {
    const user = userEvent.setup();
    await openWork({ work: { tasks: [customerTask(1, { title: "Call back" })], refuse: { completeTask: { status: 428, slug: "precondition-required" } } } });
    await user.click(within(taskRow("Call back")).getByRole("button", { name: "Complete" }));
    await user.click(within(dialog()).getByRole("button", { name: "Complete" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("This change needs the record's current version. Reload it and try again.");
    expect(within(alert).getByRole("button", { name: "Reload" })).toBeInTheDocument();
  });

  it("Two_clicks_in_one_moment_add_one_task", async () => {
    const user = userEvent.setup();
    const app = await openWork();
    await user.click(within(tasks()).getByRole("button", { name: "Add task" }));
    await fillTask(user, "Call about the trade-in");
    const save = within(dialog()).getByRole("button", { name: "Add task" });
    act(() => {
      fireEvent.click(save);
      fireEvent.click(save);
    });
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "createTask")).toHaveLength(1);
  });

  it("Two_clicks_in_one_moment_complete_once", async () => {
    const user = userEvent.setup();
    const app = await openWork({ work: { tasks: [customerTask(1, { title: "Call back" })] } });
    await user.click(within(taskRow("Call back")).getByRole("button", { name: "Complete" }));
    const save = within(dialog()).getByRole("button", { name: "Complete" });
    act(() => {
      fireEvent.click(save);
      fireEvent.click(save);
    });
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(requestsOf(app, "completeTask")).toHaveLength(1);
  });

  it.each([
    { what: "no answer", setUp: (app: App) => app.crm.state.work.dropOn.push("completeTask") },
    { what: "the API's own 500", setUp: (app: App) => (app.crm.state.work.refuse.completeTask = { status: 500, slug: "server-error" }) },
  ])("Complete with no clear outcome ($what) says we could not tell, keeps the outcome and reads again", async ({ setUp }) => {
    const user = userEvent.setup();
    const app = await openWork({ work: { tasks: [customerTask(1, { title: "Call back" })] } });
    setUp(app);
    const reads = requestsOf(app, "listTasks").length;
    await user.click(within(taskRow("Call back")).getByRole("button", { name: "Complete" }));
    await user.type(within(dialog()).getByRole("textbox", { name: "Outcome (optional)" }), "Made-up outcome");
    await user.click(within(dialog()).getByRole("button", { name: "Complete" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether this was saved.");
    expect(within(dialog()).getByRole("textbox", { name: "Outcome (optional)" })).toHaveValue("Made-up outcome");
    await waitFor(() => {
      expect(requestsOf(app, "listTasks").length).toBeGreaterThan(reads);
    });
    await noAxeViolations();
  });
});
