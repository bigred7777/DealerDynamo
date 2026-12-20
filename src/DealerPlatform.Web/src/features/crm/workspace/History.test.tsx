import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { fakeMe } from "../../../test/fakeAccount";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { crmId, crmStore, exampleStore } from "../../../test/fixtures/crm";
import { customer360 } from "../../../test/fixtures/crmCustomers";
import {
  historyActivity,
  historyMessage,
  manyMessages,
  openWorkspace,
  workspaceCustomer,
  workspaceCustomerId,
  workspaceStoreId,
} from "../../../test/crmWorkspace";
import { renderCrmArea } from "../../../test/crmArea";
import { appSettled } from "../../../test/settled";

const historyList = () => screen.getByRole("list", { name: "Conversation and history" });
const rows = () => within(historyList()).getAllByRole("listitem");
const row = (heading: string) => within(historyList()).getAllByRole("heading", { level: 3, name: heading })[0]?.closest("li") as HTMLElement;
const customersOnly = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read", "customer.write"] });

/** Everything kept in a browser storage, as one text. */
const storageText = (storage: Storage) =>
  Array.from({ length: storage.length }, (_, i) => {
    const key = storage.key(i) ?? "";
    return `${key}=${storage.getItem(key) ?? ""}`;
  }).join("\n");

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

describe("History", () => {
  it("Loading_shows_a_status", async () => {
    const app = renderCrmArea(`/crm/customers/${workspaceCustomerId}`, { crm: { customers: [workspaceCustomer()], timeline: { [workspaceCustomerId]: [] } } });
    const held = app.crm.hold("GET", `/api/customers/${workspaceCustomerId}/timeline`);
    await held.arrived;
    expect(await screen.findByRole("status", { name: "Loading the history" })).toBeInTheDocument();
    await axe(document.body).then((result) => {
      expect(result).toHaveNoViolations();
    });
    held.release();
    expect(await screen.findByText("Nothing has happened with this customer yet.")).toBeInTheDocument();
  });

  it("History_is_the_first_tab_and_shown_on_arrival", async () => {
    await openWorkspace();
    const tabs = screen.getByRole("tablist", { name: "Customer" });
    expect(within(tabs).getAllByRole("tab").map((tab) => tab.textContent)).toEqual(["History", "Tasks and appointments", "Details"]);
    expect(screen.getByRole("tab", { name: "History" })).toHaveAttribute("aria-selected", "true");
  });

  it("Empty_says_nothing_has_happened", async () => {
    await openWorkspace();
    expect(await screen.findByText("Nothing has happened with this customer yet.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("Failed_says_so_and_Try_again_reads_again", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea(`/crm/customers/${workspaceCustomerId}`, {
      crm: { customers: [workspaceCustomer()], timeline: { [workspaceCustomerId]: [historyMessage(1, 5)] } },
    });
    app.crm.state.messages.failTimeline = { status: 500, slug: "server-error", times: 3 };
    expect(await screen.findByRole("heading", { level: 2, name: "The history could not be loaded" })).toBeInTheDocument();
    await noAxeViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await screen.findByText("Made-up message 1.")).toBeInTheDocument();
  });

  it("A_mixed_history_reads_in_words_newest_first", async () => {
    await openWorkspace({
      timeline: [
        historyMessage(1, 5, { direction: "Inbound", deliveryStatus: "Received", body: "Is the blue one still there?\nAsking for my brother." }),
        historyActivity(2, 10, {
          outcome: "message_failed",
          body: `Sms message ${crmId("e5", 3)} was not sent: channel-not-live.`,
        }),
        historyMessage(3, 15, { deliveryStatus: "Failed", body: "Can you come in today?" }),
        historyMessage(4, 20, { channel: "Email", deliveryStatus: "Queued", subject: "Your visit", body: "See you soon.", userDisplayName: "Casey Placeholder" }),
        historyActivity(5, 30, { kind: "Call", direction: "Outbound", outcome: "Left a voicemail", durationSeconds: 120, userDisplayName: "Casey Placeholder" }),
        historyMessage(6, 40, { deliveryStatus: "Sent", body: "Automated reminder." }),
        historyActivity(7, 50, { outcome: "sla_breached", body: "The first-response deadline passed without a response." }),
      ],
    });
    expect(rows()).toHaveLength(6);
    expect(within(historyList()).getAllByRole("heading", { level: 3 }).map((h) => h.textContent)).toEqual([
      "Text from the customer",
      "Text to the customer",
      "Email to the customer",
      "Call to the customer",
      "Text to the customer",
      "The first-response deadline passed without a response.",
    ]);
    const reply = row("Text from the customer");
    expect(reply).toHaveTextContent("18 Dec 2026, 9:55 AM");
    expect(reply).not.toHaveTextContent(/Queued|Sent|Delivered/);
    const failed = rows()[1] as HTMLElement;
    expect(failed).toHaveTextContent("Not sent");
    expect(failed).toHaveTextContent("Texts cannot be sent from this store right now. DealerDynamo support can help.");
    const email = row("Email to the customer");
    expect(email).toHaveTextContent("Queued");
    expect(email).toHaveTextContent("Subject: Your visit");
    expect(email).toHaveTextContent("Sent by Casey Placeholder");
    expect(row("Call to the customer")).toHaveTextContent("Outcome: Left a voicemail");
    expect(row("Call to the customer")).toHaveTextContent("2 minutes");
    expect(row("Call to the customer")).toHaveTextContent("By Casey Placeholder");
    // An automated message names nobody.
    expect(rows()[4]).not.toHaveTextContent(/Sent by/);
    // No id or reason slug anywhere.
    expect(historyList().textContent).not.toMatch(/[0-9a-f]{8}-[0-9a-f]{4}|channel-not-live|sla_breached/);
    await noAxeViolations();
  });

  it("Bodies_keep_their_line_breaks_and_a_1600_character_text_wraps", async () => {
    const long = "A".repeat(1600);
    await openWorkspace({ timeline: [historyMessage(1, 5, { body: long }), historyMessage(2, 6, { body: "one\ntwo" })] });
    const body = within(rows()[0] as HTMLElement).getByText(long);
    // The rule (pre-wrap, wrap anywhere) is checked on the stylesheet in config/crmWorkspaceStyles.test.ts.
    expect(body.className.split(" ").some((name) => /(^|_)body(_|$)/.test(name))).toBe(true);
    expect(within(rows()[1] as HTMLElement).getByText((_, element) => element?.textContent === "one\ntwo" && element.tagName === "P")).toBeInTheDocument();
  });

  it("An_outbound_email_shows_as_text_and_runs_nothing", async () => {
    await openWorkspace({
      timeline: [historyMessage(1, 5, { channel: "Email", subject: "Ready", body: '<p>Hello O&#39;Brien,</p><p>Your car is ready.</p><img src="x" alt="">' })],
    });
    const body = within(rows()[0] as HTMLElement).getByText((_, element) => element?.tagName === "P" && element.textContent === "Hello O'Brien,\nYour car is ready.");
    expect(body.querySelector("p, img")).toBeNull();
    expect(historyList().querySelector("img")).toBeNull();
  });

  it("Show_earlier_reads_the_next_page_with_the_cursor_and_keeps_the_rows", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({ timeline: manyMessages(60) });
    expect(rows()).toHaveLength(50);
    const held = app.crm.hold("GET", `/api/customers/${workspaceCustomerId}/timeline`);
    const reads = app.crm.state.messages.timelineReads;
    await user.click(screen.getByRole("button", { name: "Show earlier" }));
    await held.arrived;
    expect(rows()).toHaveLength(50);
    held.release();
    await waitFor(() => {
      expect(rows()).toHaveLength(60);
    });
    expect(app.crm.state.messages.timelineReads).toBe(reads + 1);
    expect(screen.queryByRole("button", { name: "Show earlier" })).not.toBeInTheDocument();
    // The button is gone: focus is on the first row it brought.
    expect(within(rows()[50] as HTMLElement).getByRole("heading", { level: 3 })).toHaveFocus();
    expect(screen.getByText("Made-up message 60.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("A_reply_pushed_while_the_history_is_open_appears_and_is_announced_without_its_text", async () => {
    const app = await openWorkspace({ timeline: [historyMessage(1, 30)] });
    await waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    const reply = historyMessage(2, 0, { direction: "Inbound", deliveryStatus: "Received", body: "Yes, Saturday works." });
    app.crm.state.messages.timeline[workspaceCustomerId.toLowerCase()]?.unshift(reply);
    act(() => {
      const payload = { messageId: reply.id, customerId: workspaceCustomerId, rooftopId: workspaceStoreId, assignedUserId: fakeMe.userId };
      fakeRealtime().emitCrm("notify", "crm.message.received", payload);
      fakeRealtime().emitCrm("assigned", "crm.message.received", payload);
    });
    expect(await within(historyList()).findByText("Yes, Saturday works.")).toBeInTheDocument();
    const status = screen.getByTestId("history-news");
    expect(status).toHaveTextContent("New text from the customer. It is at the top of the history.");
    expect(status).not.toHaveTextContent("Saturday");
    for (const region of document.querySelectorAll("[aria-live], [role=status], [role=alert]")) {
      expect(region.textContent).not.toContain("Saturday");
    }
    await noAxeViolations();
  });

  it("A_customers_only_person_sees_the_history_and_no_composer", async () => {
    await openWorkspace({ stores: [customersOnly], timeline: [historyMessage(1, 5)] });
    expect(screen.getByText("Made-up message 1.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Send/ })).not.toBeInTheDocument();
    expect(screen.getByText("You cannot write to customers for Example Motors. Ask a manager if you need to.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("Times_are_in_the_store_s_zone_for_a_viewer_elsewhere", async () => {
    await openWorkspace({ viewerZone: "America/Los_Angeles", timeline: [historyMessage(1, 5)] });
    expect(rows()[0]).toHaveTextContent("18 Dec 2026, 9:55 AM");
  });

  it("Message_text_never_reaches_the_console_storage_title_or_address", async () => {
    const spies = (["log", "info", "warn", "error", "debug"] as const).map((name) => vi.spyOn(console, name));
    const app = await openWorkspace({
      customer: customer360(1),
      timeline: [historyMessage(1, 5, { direction: "Inbound", deliveryStatus: "Received", body: "Private words 7731." })],
    });
    expect(screen.getByText("Private words 7731.")).toBeInTheDocument();
    for (const spy of spies) {
      for (const call of spy.mock.calls) expect(JSON.stringify(call)).not.toContain("7731");
      spy.mockRestore();
    }
    const stored = storageText(sessionStorage) + storageText(localStorage);
    expect(stored).not.toContain("7731");
    expect(document.title).not.toContain("7731");
    expect(app.location()).not.toContain("7731");
    expect(JSON.stringify(app.locationState() ?? null)).not.toContain("7731");
  });
  it("A_reply_on_the_open_history_is_announced_once_with_no_toast_and_a_second_reply_is_announced_again", async () => {
    const app = await openWorkspace({ timeline: [historyMessage(1, 30)] });
    await waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    const status = screen.getByTestId("history-news");
    // Every node added to the status region is one announcement.
    const said: string[] = [];
    const watcher = new MutationObserver((records) => {
      for (const record of records) for (const node of record.addedNodes) said.push(node.textContent ?? "");
    });
    watcher.observe(status, { childList: true, characterData: true, subtree: true });
    const push = (n: number, body: string) => {
      const reply = historyMessage(n, 0, { direction: "Inbound", deliveryStatus: "Received", body });
      app.crm.state.messages.timeline[workspaceCustomerId.toLowerCase()]?.unshift(reply);
      act(() => {
        const payload = { messageId: reply.id, customerId: workspaceCustomerId, rooftopId: workspaceStoreId, assignedUserId: fakeMe.userId };
        fakeRealtime().emitCrm("assigned", "crm.message.received", payload);
        fakeRealtime().emitCrm("notify", "crm.message.received", payload);
      });
    };
    push(2, "First made-up reply.");
    expect(await within(historyList()).findByText("First made-up reply.")).toBeInTheDocument();
    await waitFor(() => {
      expect(status).toHaveTextContent("New text from the customer. It is at the top of the history.");
    });
    // The page announces it; no toast says it again.
    expect(screen.queryByText("A customer replied")).not.toBeInTheDocument();
    // A second push inside 5 seconds waits in the live queue (Task 9): its timers are run here, not waited for.
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      push(3, "Second made-up reply.");
      await act(async () => {
        await vi.advanceTimersByTimeAsync(16_000);
      });
    } finally {
      vi.useRealTimers();
    }
    expect(await within(historyList()).findByText("Second made-up reply.")).toBeInTheDocument();
    await waitFor(() => {
      expect(said.filter((text) => text === "New text from the customer. It is at the top of the history.")).toHaveLength(2);
    });
    watcher.disconnect();
    expect(screen.queryByText("A customer replied")).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("A_reply_while_another_tab_is_selected_raises_the_toast_and_back_on_History_it_does_not", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({ timeline: [historyMessage(1, 30)] });
    await waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    const push = (n: number) => {
      const reply = historyMessage(n, 0, { direction: "Inbound", deliveryStatus: "Received", body: `Made-up reply ${String(n)}.` });
      app.crm.state.messages.timeline[workspaceCustomerId.toLowerCase()]?.unshift(reply);
      act(() => {
        const payload = { messageId: reply.id, customerId: workspaceCustomerId, rooftopId: workspaceStoreId, assignedUserId: fakeMe.userId };
        fakeRealtime().emitCrm("assigned", "crm.message.received", payload);
        fakeRealtime().emitCrm("notify", "crm.message.received", payload);
      });
    };
    // History stays mounted but hidden: the reply is not announced there, so the toast says it.
    await user.click(screen.getByRole("tab", { name: "Tasks and appointments" }));
    push(2);
    expect(await screen.findAllByText("A customer replied")).not.toHaveLength(0);
    await noAxeViolations();
  });

  it("A_reply_on_the_History_tab_after_coming_back_raises_no_toast", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({ timeline: [historyMessage(1, 30)] });
    await waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    await user.click(screen.getByRole("tab", { name: "Details" }));
    await user.click(screen.getByRole("tab", { name: "History" }));
    const reply = historyMessage(2, 0, { direction: "Inbound", deliveryStatus: "Received", body: "Made-up reply." });
    app.crm.state.messages.timeline[workspaceCustomerId.toLowerCase()]?.unshift(reply);
    act(() => {
      const payload = { messageId: reply.id, customerId: workspaceCustomerId, rooftopId: workspaceStoreId, assignedUserId: fakeMe.userId };
      fakeRealtime().emitCrm("assigned", "crm.message.received", payload);
      fakeRealtime().emitCrm("notify", "crm.message.received", payload);
    });
    expect(await within(historyList()).findByText("Made-up reply.")).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByTestId("history-news")).toHaveTextContent("New text from the customer. It is at the top of the history.");
    });
    expect(screen.queryByText("A customer replied")).not.toBeInTheDocument();
  });

  it("A_message_that_was_not_sent_says_By_not_Sent_by", async () => {
    await openWorkspace({
      timeline: [
        historyMessage(1, 5, { deliveryStatus: "Failed", userDisplayName: "Casey Placeholder" }),
        historyMessage(2, 10, { deliveryStatus: "Delivered", userDisplayName: "Casey Placeholder" }),
      ],
    });
    expect(rows()[0]).toHaveTextContent("Not sent");
    expect(rows()[0]).toHaveTextContent("By Casey Placeholder");
    expect(rows()[0]).not.toHaveTextContent("Sent by");
    expect(rows()[1]).toHaveTextContent("Sent by Casey Placeholder");
  });

  it("Bodies_read_in_their_own_direction", async () => {
    await openWorkspace({ timeline: [historyMessage(1, 5, { direction: "Inbound", deliveryStatus: "Received", body: "Made-up reply." }), historyActivity(2, 10, { body: "Made-up note." })] });
    expect(within(historyList()).getByText("Made-up reply.")).toHaveAttribute("dir", "auto");
    expect(within(historyList()).getByText("Made-up note.")).toHaveAttribute("dir", "auto");
  });
});
