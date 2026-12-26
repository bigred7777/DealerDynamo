import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { crmStore, exampleStore } from "../../../test/fixtures/crm";
import { visitOf } from "../../../test/fixtures/crmShowroom";
import { leadOf, openWorkspace, workspaceCustomer, workspaceCustomerId, workspaceStoreId } from "../../../test/crmWorkspace";
import { appSettled } from "../../../test/settled";
import { crmKeys } from "../crmKeys";

const dialog = () => screen.getByRole("dialog");
const historyList = () => screen.getByRole("list", { name: "Conversation and history" });
const logRequests = (app: Awaited<ReturnType<typeof openWorkspace>>) => app.crm.workRequests.filter((r) => r.operation === "logActivity");
const customersOnly = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read", "customer.write"] });
const leadWriterOnly = crmStore({ ...exampleStore, roles: ["Custom"], permissions: ["customer.read", "lead.read", "lead.write"] });
const readOnly = crmStore({ ...exampleStore, roles: ["BDC"], permissions: ["customer.read", "lead.read"] });

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

/** Everything kept in a browser storage, as one text. */
const storageText = (storage: Storage) =>
  Array.from({ length: storage.length }, (_, i) => {
    const key = storage.key(i) ?? "";
    return `${key}=${storage.getItem(key) ?? ""}`;
  }).join("\n");

describe("Log what happened", () => {
  it("Log_a_call_links_the_acting_lead", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    expect(dialog()).toHaveAccessibleName("Log a call");
    expect(dialog()).toHaveTextContent("This goes on the customer's open lead at Example Motors.");
    expect(within(dialog()).getByRole("radio", { name: "You called them" })).toBeChecked();
    expect(within(dialog()).getByRole("radio", { name: "Just now" })).toBeChecked();
    await noAxeViolations();
    await user.type(within(dialog()).getByRole("textbox", { name: "Outcome" }), "Left a voicemail");
    await user.type(within(dialog()).getByRole("textbox", { name: "Length in minutes" }), "3");
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Will call back Monday.");
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(logRequests(app).map((r) => r.body)).toEqual([
      {
        kind: "Call",
        customerId: workspaceCustomerId,
        leadId: leadOf(1).id,
        direction: "Outbound",
        outcome: "Left a voicemail",
        durationSeconds: 180,
        body: "Will call back Monday.",
      },
    ]);
    expect(await screen.findAllByText("Call logged.")).not.toHaveLength(0);
    // The new row is in the history at the top (it happened just now), and focus is back on the button that opened the dialog.
    await waitFor(() => {
      expect(within(historyList()).getAllByRole("heading", { level: 3 })[0]).toHaveTextContent("Call to the customer");
    });
    expect(within(historyList()).getAllByRole("listitem")[0]).toHaveTextContent("Outcome: Left a voicemail");
    expect(screen.getByRole("button", { name: "Log a call" })).toHaveFocus();
  });

  it("A_customer_write_only_person_logs_against_the_customer_alone", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({ stores: [customersOnly] });
    await user.click(screen.getByRole("button", { name: "Add a note" }));
    expect(dialog()).toHaveTextContent("This goes on the customer's record.");
    await user.type(within(dialog()).getByRole("textbox", { name: /^Note/ }), "Prefers mornings.");
    await user.click(within(dialog()).getByRole("button", { name: "Add note" }));
    await waitFor(() => {
      expect(logRequests(app)).toHaveLength(1);
    });
    expect(logRequests(app)[0]?.body).toEqual({ kind: "Note", customerId: workspaceCustomerId, body: "Prefers mornings." });
    expect(await screen.findAllByText("Note added.")).not.toHaveLength(0);
  });

  it("With_lead_write_and_no_open_lead_the_log_goes_on_the_customer", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({ customer: workspaceCustomer({ leads: [] }) });
    await user.click(screen.getByRole("button", { name: "Log a visit" }));
    expect(dialog()).toHaveTextContent("This goes on the customer's record.");
    await user.click(within(dialog()).getByRole("button", { name: "Log visit" }));
    await waitFor(() => {
      expect(logRequests(app)).toHaveLength(1);
    });
    expect(logRequests(app)[0]?.body).toEqual({ kind: "Visit", customerId: workspaceCustomerId });
  });

  it("Log_a_visit_says_it_only_adds_to_the_history", async () => {
    const user = userEvent.setup();
    await openWorkspace();
    await user.click(screen.getByRole("button", { name: "Log a visit" }));
    expect(dialog()).toHaveAccessibleDescription(
      "This goes on the customer's open lead at Example Motors. This only adds to the history. If the customer is in the showroom now, use Log a showroom visit.",
    );
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Cancel" }));
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    expect(dialog()).toHaveAccessibleDescription("This goes on the customer's open lead at Example Motors.");
  });

  it("Log_a_visit_for_someone_in_the_showroom_says_where_their_visit_is_and_follows_the_list", async () => {
    const user = userEvent.setup();
    const here = visitOf(1, { customerId: workspaceCustomerId, customerName: "Jordan Sample" });
    const app = await openWorkspace({ crm: { showroom: { visits: { [workspaceStoreId]: [here] } } } });
    await screen.findByRole("link", { name: "In the showroom now" });
    const reads = () => app.crm.showroomRequests.length;
    const before = reads();
    await user.click(screen.getByRole("button", { name: "Log a visit" }));
    expect(dialog()).toHaveAccessibleDescription(
      "This goes on the customer's open lead at Example Motors. This only adds to the history. The customer's showroom visit is under In the showroom now.",
    );
    await noAxeViolations();
    // The page's own control has read the list: the dialog asks nothing more.
    expect(reads()).toBe(before);
    // The visit ends meanwhile: the control is the button again, and the words with it.
    app.crm.state.showroom.visits[workspaceStoreId] = [];
    await act(() => app.queryClient.invalidateQueries({ queryKey: crmKeys.openVisits(workspaceStoreId) }));
    await screen.findByText(/use Log a showroom visit\.$/);
    expect(dialog()).toHaveAccessibleDescription(
      "This goes on the customer's open lead at Example Motors. This only adds to the history. If the customer is in the showroom now, use Log a showroom visit.",
    );
  });

  it("Log_a_visit_at_a_store_where_someone_else_is_in_the_showroom_names_the_button", async () => {
    const user = userEvent.setup();
    await openWorkspace({ crm: { showroom: { visits: { [workspaceStoreId]: [visitOf(2)] } } } });
    await appSettled();
    await user.click(screen.getByRole("button", { name: "Log a visit" }));
    expect(dialog()).toHaveAccessibleDescription(/use Log a showroom visit\.$/);
  });

  it("Log_a_visit_with_a_visit_left_open_on_an_earlier_day_names_the_button", async () => {
    const user = userEvent.setup();
    await openWorkspace({ crm: { showroom: { visits: { [workspaceStoreId]: [visitOf(1, { customerId: workspaceCustomerId, arrivedAt: "2026-12-17T15:00:00Z" })] } } } });
    await appSettled();
    await user.click(screen.getByRole("button", { name: "Log a visit" }));
    expect(dialog()).toHaveAccessibleDescription(/use Log a showroom visit\.$/);
  });

  it("Log_a_visit_names_the_other_button_only_to_people_who_have_it", async () => {
    const user = userEvent.setup();
    await openWorkspace({ stores: [customersOnly] });
    expect(screen.queryByRole("button", { name: "Log a showroom visit" })).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Log a visit" }));
    expect(dialog()).toHaveAccessibleDescription("This goes on the customer's record. This only adds to the history.");
  });

  it("Nothing_to_log_with_neither_permission", async () => {
    const app = await openWorkspace({ stores: [readOnly] });
    expect(screen.queryByRole("button", { name: "Log a call" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Add a note" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Log a visit" })).not.toBeInTheDocument();
    expect(logRequests(app)).toHaveLength(0);
  });

  it("Lead_write_without_an_open_lead_and_without_customer_write_offers_no_log", async () => {
    await openWorkspace({ stores: [leadWriterOnly], customer: workspaceCustomer({ leads: [] }) });
    expect(screen.queryByRole("button", { name: "Log a call" })).not.toBeInTheDocument();
  });

  it("A_call_they_made_says_so", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    await user.click(within(dialog()).getByRole("radio", { name: "They called you" }));
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    await waitFor(() => {
      expect(logRequests(app)).toHaveLength(1);
    });
    expect(logRequests(app)[0]?.body).toMatchObject({ kind: "Call", direction: "Inbound" });
    expect(logRequests(app)[0]?.body).not.toHaveProperty("durationSeconds");
  });

  it("Field_rules_refuse_before_anything_is_sent", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    fireEvent.change(within(dialog()).getByRole("textbox", { name: "Outcome" }), { target: { value: "O".repeat(201) } });
    await user.type(within(dialog()).getByRole("textbox", { name: "Length in minutes" }), "2.5");
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    expect(await within(dialog()).findByText("Shorten the outcome: at most 200 characters.")).toBeInTheDocument();
    expect(within(dialog()).getByText("Enter the length as whole minutes, from 0 to 1,440.")).toBeInTheDocument();
    expect(within(dialog()).getByRole("textbox", { name: "Outcome" })).toHaveFocus();
    await noAxeViolations();
    expect(logRequests(app)).toHaveLength(0);
  });

  it("A_note_needs_text", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.click(screen.getByRole("button", { name: "Add a note" }));
    await user.click(within(dialog()).getByRole("button", { name: "Add note" }));
    expect(await within(dialog()).findByText("Type the note.")).toBeInTheDocument();
    expect(within(dialog()).getByRole("textbox", { name: /^Note/ })).toHaveFocus();
    expect(logRequests(app)).toHaveLength(0);
  });

  it("Earlier_sends_the_store_time_instant_for_a_Pacific_viewer", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({ viewerZone: "America/Los_Angeles" });
    await user.click(screen.getByRole("button", { name: "Log a visit" }));
    await user.click(within(dialog()).getByRole("radio", { name: "Earlier" }));
    fireEvent.change(within(dialog()).getByLabelText("Day (required)"), { target: { value: "2026-12-17" } });
    fireEvent.change(within(dialog()).getByLabelText("Time (required)"), { target: { value: "16:30" } });
    // The echo names the store's zone for a viewer elsewhere.
    expect(dialog()).toHaveTextContent("4:30 PM, Eastern Time");
    await noAxeViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Log visit" }));
    await waitFor(() => {
      expect(logRequests(app)).toHaveLength(1);
    });
    expect(logRequests(app)[0]?.body).toMatchObject({ kind: "Visit", occurredAt: "2026-12-17T21:30:00.000Z" });
  });

  it("A_future_time_is_refused_and_nothing_is_sent", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    await user.click(within(dialog()).getByRole("radio", { name: "Earlier" }));
    fireEvent.change(within(dialog()).getByLabelText("Day (required)"), { target: { value: "2026-12-18" } });
    fireEvent.change(within(dialog()).getByLabelText("Time (required)"), { target: { value: "10:05" } });
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    expect(await within(dialog()).findByText("That time has not come yet. Enter when it happened.")).toBeInTheDocument();
    expect(logRequests(app)).toHaveLength(0);
  });

  it("A_partly_typed_date_says_Enter_a_whole_date", async () => {
    const user = userEvent.setup();
    await openWorkspace();
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    await user.click(within(dialog()).getByRole("radio", { name: "Earlier" }));
    fireEvent.change(within(dialog()).getByLabelText("Day (required)"), { target: { value: "" } });
    fireEvent.change(within(dialog()).getByLabelText("Time (required)"), { target: { value: "" } });
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    expect(await within(dialog()).findByText("Enter a whole date.")).toBeInTheDocument();
    expect(within(dialog()).getByText("Enter a whole time.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("After_logging_history_my_day_and_the_lead_are_read_again", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    const reads = app.crm.state.messages.timelineReads;
    const myDays = app.crm.myDayReads();
    const myDay = crmKeys.myDay(workspaceStoreId);
    app.queryClient.setQueryData(myDay, { today: "2026-12-18" });
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    await waitFor(() => {
      expect(app.crm.state.messages.timelineReads).toBeGreaterThan(reads);
    });
    // My day is not on screen here: it is marked stale, so the next visit reads it (no read now).
    expect(app.crm.myDayReads()).toBe(myDays);
    expect(app.queryClient.getQueryState(myDay)?.isInvalidated).toBe(true);
  });

  it("A_refusal_keeps_what_was_typed_and_says_why", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    app.crm.state.work.refuse.logActivity = { status: 400, slug: "validation-failed", extensions: { errors: { occurredAt: ["Must not be more than 5 minutes in the future."] } } };
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Kept words");
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    expect(await within(dialog()).findByText("That time has not come yet. Enter when it happened.")).toBeInTheDocument();
    expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Kept words");
    app.crm.state.work.refuse.logActivity = { status: 403, slug: "forbidden" };
    const meReads = () => app.account.requests.filter((r) => r.path === "/api/me").length;
    const before = meReads();
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("It was not saved.");
    expect(alert).toHaveTextContent("You no longer have access to this.");
    expect(alert).not.toHaveTextContent("Kept words");
    await waitFor(() => {
      expect(meReads()).toBeGreaterThan(before);
    });
    expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Kept words");
    await noAxeViolations();
  });

  it.each([
    { name: "no answer", drop: true },
    { name: "a 502 from a gateway", refusal: { status: 502, slug: "bad-gateway", raw: true } },
    { name: "a 500 that is not the API's own", refusal: { status: 500, slug: "x", raw: true } },
  ])("After $name it says we could not tell and reads the history again", async ({ drop, refusal }) => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    if (drop === true) app.crm.state.work.dropOn.push("logActivity");
    if (refusal !== undefined) app.crm.state.work.refuse.logActivity = refusal;
    const reads = app.crm.state.messages.timelineReads;
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Maybe saved");
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether this was saved.");
    expect(alert).toHaveTextContent("Check the history before you log it again.");
    expect(within(dialog()).getByRole("textbox", { name: "Notes" })).toHaveValue("Maybe saved");
    await waitFor(() => {
      expect(app.crm.state.messages.timelineReads).toBeGreaterThan(reads);
    });
  });

  it("The_API_s_own_503_says_it_was_not_saved", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    app.crm.state.work.refuse.logActivity = { status: 503, slug: "service-unavailable" };
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    const alert = await within(dialog()).findByRole("alert");
    expect(alert).toHaveTextContent("It was not saved.");
    expect(alert).toHaveTextContent("DealerDynamo is busy. Try again in a minute.");
  });

  it("Two_clicks_in_one_moment_log_once", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    const save = within(dialog()).getByRole("button", { name: "Log call" });
    // Two clicks in the same moment, before the busy button has rendered (a quick double press or Enter twice).
    act(() => {
      fireEvent.click(save);
      fireEvent.click(save);
    });
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(logRequests(app)).toHaveLength(1);
  });

  it("Typed_text_never_reaches_the_console_keys_storage_the_address_or_history_state", async () => {
    const spies = (["log", "info", "warn", "error", "debug"] as const).map((level) => vi.spyOn(console, level));
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    await user.type(within(dialog()).getByRole("textbox", { name: "Outcome" }), "Secret outcome words");
    await user.type(within(dialog()).getByRole("textbox", { name: "Notes" }), "Secret note words");
    app.crm.state.work.refuse.logActivity = { status: 409, slug: "conflict" };
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    await within(dialog()).findByRole("alert");
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    await appSettled();
    const printed = spies.flatMap((spy) => spy.mock.calls.map((call) => call.map(String).join(" "))).join("\n");
    for (const spy of spies) spy.mockRestore();
    for (const secret of ["Secret outcome words", "Secret note words"]) {
      expect(printed).not.toContain(secret);
      expect(window.location.href).not.toContain(secret);
      expect(JSON.stringify(window.history.state)).not.toContain(secret);
      expect(storageText(window.localStorage)).not.toContain(secret);
      expect(storageText(window.sessionStorage)).not.toContain(secret);
      expect(JSON.stringify(app.queryClient.getQueryCache().getAll().map((q) => q.queryKey))).not.toContain(secret);
      expect(JSON.stringify(app.queryClient.getMutationCache().getAll().map((m) => m.state.variables))).not.toContain(secret);
      for (const region of document.querySelectorAll("[aria-live], [role=status], [role=alert]")) expect(region.textContent).not.toContain(secret);
    }
  });

  it("The_acting_store_decides_the_lead", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({ customer: workspaceCustomer({ leads: [leadOf(1, { rooftopId: "00000000-0000-4000-8000-0000000000c9" })] }) });
    await user.click(screen.getByRole("button", { name: "Log a call" }));
    expect(dialog()).toHaveTextContent("This goes on the customer's record.");
    await user.click(within(dialog()).getByRole("button", { name: "Log call" }));
    await waitFor(() => {
      expect(logRequests(app)).toHaveLength(1);
    });
    expect(logRequests(app)[0]?.body).not.toHaveProperty("leadId");
    expect(workspaceStoreId).toBe(exampleStore.rooftopId);
  });
});
