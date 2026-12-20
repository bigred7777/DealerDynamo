import { describe, expect, it } from "vitest";
import { crmId } from "../../../test/fixtures/crm";
import { timelineItem, type TimelineItem } from "../../../test/fixtures/crmMessages";
import { historyItems, type EventEntry, type MessageEntry } from "./historyItems";

const at = (minute: number) => `2026-12-18T14:${String(minute).padStart(2, "0")}:00Z`;
const message = (n: number, overrides: Partial<TimelineItem> = {}) =>
  timelineItem({ type: "Message", id: crmId("e1", n), at: at(n), channel: "Sms", direction: "Outbound", deliveryStatus: "Sent", body: `Message ${String(n)}`, ...overrides });
const note = (n: number, overrides: Partial<TimelineItem> = {}) => timelineItem({ type: "Activity", id: crmId("e2", n), at: at(n), kind: "Note", ...overrides });
const failure = (n: number, of: string, reason: string, channel = "Sms") =>
  note(n, { outcome: "message_failed", body: `${channel} message ${of} was not sent: ${reason}.` });

const messages = (items: TimelineItem[]) => historyItems(items).filter((e): e is MessageEntry => e.kind === "message");
const events = (items: TimelineItem[]) => historyItems(items).filter((e): e is EventEntry => e.kind === "event");

describe("historyItems", () => {
  it("keeps_newest_first_across_pages", () => {
    // Two pages as the server sent them, each newest first.
    const entries = historyItems([message(9), note(8, { body: "Called back", userDisplayName: "Casey Placeholder" }), message(5), message(3)]);
    expect(entries.map((e) => e.id)).toEqual([crmId("e1", 9), crmId("e2", 8), crmId("e1", 5), crmId("e1", 3)]);
  });

  it("folds_a_failure_note_into_its_message_with_the_reason_in_words", () => {
    const failed = message(3, { deliveryStatus: "Failed" });
    const entries = historyItems([failure(4, crmId("e1", 3), "allowance-exceeded"), failed]);
    expect(entries).toHaveLength(1);
    expect(entries[0]).toMatchObject({ kind: "message", state: "NotSent", failure: "The store has used this month's texts." });
  });

  it.each([
    ["sms-no-optin", "Sms", "The customer had not agreed to get texts at this number, or asked not to."],
    ["email-opted-out", "Email", "The customer asked not to get email at this address."],
    ["email-undeliverable", "Email", "Email to this address bounced."],
    ["quiet-hours", "Sms", "It was too late in the day to send it."],
    ["expired-quiet-hours", "Sms", "It was too late in the day to send it."],
    ["quiet-hours-no-common-window", "Sms", "There was no time the store may text this number."],
    ["tenant-inactive", "Sms", "Sending is paused for your dealership."],
    ["channel-not-live", "Sms", "Texts cannot be sent from this store right now. DealerDynamo support can help."],
    ["channel-not-entitled", "Email", "Email cannot be sent from this store right now. DealerDynamo support can help."],
    ["channel-disabled", "Sms", "Texts cannot be sent from this store right now. DealerDynamo support can help."],
    ["no-connection", "Sms", "Texts cannot be sent from this store right now. DealerDynamo support can help."],
    ["email-sender-not-provisioned", "Email", "Email cannot be sent from this store right now. DealerDynamo support can help."],
    ["connection-auth-failed", "Email", "Email cannot be sent from this store right now. DealerDynamo support can help."],
    ["allowance-exceeded", "Email", "The store has used this month's email."],
    ["provider-optout (21610)", "Sms", "The customer's phone company says they asked to stop."],
    ["send-attempts-exhausted", "Sms", "It could not be sent."],
    ["30007", "Sms", "It could not be sent."],
  ])("a failure for %s reads in words", (reason, channel, words) => {
    const failed = message(3, { deliveryStatus: "Failed", channel: channel as "Sms" | "Email" });
    expect(messages([failure(4, crmId("e1", 3), reason, channel), failed])[0]?.failure).toBe(words);
  });

  it("unknown_reason_reads_It_could_not_be_sent", () => {
    expect(messages([message(3, { deliveryStatus: "Failed" })])[0]).toMatchObject({ state: "NotSent", failure: "It could not be sent." });
  });

  it("a_failure_note_whose_message_is_not_loaded_stands_alone", () => {
    const entries = events([failure(4, crmId("e1", 3), "channel-not-live")]);
    expect(entries).toEqual([
      expect.objectContaining({
        title: "A text to the customer was not sent",
        lines: ["Texts cannot be sent from this store right now. DealerDynamo support can help."],
      }),
    ]);
  });

  it("folds_unknown_outcome_confirmed_sent_and_bounced_after_delivery", () => {
    const unknown = note(6, {
      outcome: "message_failed",
      body: `Sms message ${crmId("e1", 1)} may or may not have reached the provider; it will not be resent automatically: send-outcome-unknown.`,
    });
    const confirmed = note(7, { outcome: "confirmed_sent", body: `Sms message ${crmId("e1", 2)} was given up, but the provider has confirmed it was sent (it was not sent again).` });
    const bounced = note(8, {
      outcome: "bounced_after_delivery",
      body: `Email message ${crmId("e1", 3)} was reported delivered, but the address has since hard-bounced: it is marked undeliverable.`,
    });
    const entries = historyItems([
      bounced,
      confirmed,
      unknown,
      message(3, { channel: "Email", deliveryStatus: "Delivered" }),
      message(2, { deliveryStatus: "Delivered" }),
      message(1, { deliveryStatus: "Failed" }),
    ]);
    expect(entries.map((e) => e.kind)).toEqual(["message", "message", "message"]);
    const [third, second, first] = entries as MessageEntry[];
    expect(third).toMatchObject({ state: "Delivered", later: "Delivered, but the address bounced later." });
    expect(second).toMatchObject({ state: "Delivered", later: undefined, failure: undefined });
    expect(first).toMatchObject({ state: "NotSent", failure: "It may not have reached the customer. It was not sent again." });
    // Alone: a bounce still says so; a late confirmation says nothing more.
    expect(events([bounced]).map((e) => e.title)).toEqual(["An email to the customer bounced after it was delivered"]);
    expect(historyItems([confirmed])).toEqual([]);
  });

  it.each([
    ["Queued", "Queued"],
    ["Sending", "Queued"],
    ["Sent", "Sent"],
    ["Delivered", "Delivered"],
    ["Failed", "NotSent"],
  ] as const)("an outbound %s message reads %s", (status, state) => {
    expect(messages([message(1, { deliveryStatus: status })])[0]?.state).toBe(state);
  });

  it("an_inbound_message_has_no_state_and_names_nobody", () => {
    const entry = messages([message(1, { direction: "Inbound", deliveryStatus: "Received", userDisplayName: null })])[0];
    expect(entry).toMatchObject({ direction: "Inbound", state: undefined, by: undefined });
  });

  it("a_person_s_own_message_names_them_and_an_outbound_email_is_html", () => {
    const entry = messages([message(1, { channel: "Email", subject: "Your visit", userDisplayName: "Casey Placeholder" })])[0];
    expect(entry).toMatchObject({ by: "Casey Placeholder", html: true, subject: "Your visit" });
    expect(messages([message(2, { channel: "Email", direction: "Inbound" })])[0]?.html).toBe(false);
    expect(messages([message(3)])[0]?.html).toBe(false);
  });

  it("activities_read_in_words", () => {
    const entries = events([
      timelineItem({ type: "Activity", id: crmId("e3", 1), at: at(9), kind: "Call", direction: "Outbound", outcome: "Left a voicemail", durationSeconds: 300, userDisplayName: "Casey Placeholder" }),
      timelineItem({ type: "Activity", id: crmId("e3", 2), at: at(8), kind: "Call", direction: "Inbound", durationSeconds: 20 }),
      timelineItem({ type: "Activity", id: crmId("e3", 3), at: at(7), kind: "Sms", direction: "Outbound", body: "Texted from my phone" }),
      timelineItem({ type: "Activity", id: crmId("e3", 4), at: at(6), kind: "Visit", direction: "Inbound", body: "Showroom visit (Fresh)." }),
      timelineItem({ type: "Activity", id: crmId("e3", 5), at: at(5), kind: "TaskCompleted", body: "Task completed: Send the price sheet", outcome: "Sent by email", userDisplayName: "Name unavailable" }),
      timelineItem({ type: "Activity", id: crmId("e3", 6), at: at(4), kind: "Note", body: "Prefers mornings", userDisplayName: "Casey Placeholder", userId: crmId("b0", 2) }),
      timelineItem({ type: "Activity", id: crmId("e3", 7), at: at(3), kind: "Note", direction: "Inbound", body: "Is the blue one still there?" }),
    ]);
    expect(entries.map((e) => [e.title, e.lines, e.body, e.by])).toEqual([
      ["Call to the customer", ["Outcome: Left a voicemail", "5 minutes"], undefined, "Casey Placeholder"],
      ["Call from the customer", ["Under a minute"], undefined, undefined],
      ["Text to the customer, logged", [], "Texted from my phone", undefined],
      ["Visit", [], "Showroom visit (Fresh).", undefined],
      ["Task completed", ["Send the price sheet", "Outcome: Sent by email"], undefined, "Name unavailable"],
      ["Note", [], "Prefers mornings", "Casey Placeholder"],
      ["Comments sent with the lead", [], "Is the blue one still there?", undefined],
    ]);
  });

  it("system_notes_by_slug_in_words", () => {
    const entries = events([
      note(9, { outcome: "opted_out", body: "The customer opted out of Sms (sms-keyword). A confirmation text was sent." }),
      note(8, { outcome: "opted_out", body: "The customer opted out of Email (unsubscribe-link)." }),
      note(7, { outcome: "sla_breached", body: "The first-response deadline passed without a response." }),
      note(6, { outcome: "process_stopped", body: "Sales process stopped: customer-replied." }),
      note(5, { outcome: "process_step_skipped", body: "Sales process step 2 (Sms) was not sent automatically: sms-no-optin." }),
    ]);
    expect(entries.map((e) => [e.title, e.body])).toEqual([
      ["The customer asked not to get texts.", undefined],
      ["The customer asked not to get email.", undefined],
      ["The first-response deadline passed without a response.", undefined],
      ["The sales process stopped.", undefined],
      ["A sales process step was not sent.", undefined],
    ]);
  });

  it("never_an_id_or_slug_in_any_word", () => {
    const id = crmId("e1", 3);
    const entries = historyItems([
      failure(10, id, "channel-not-live"),
      failure(9, crmId("e1", 99), "allowance-exceeded", "Email"),
      note(8, { outcome: "opted_out", body: "The customer opted out of Sms (sms-keyword)." }),
      note(7, { outcome: "process_stopped", body: "Sales process stopped: opted-out." }),
      message(3, { deliveryStatus: "Failed" }),
    ]);
    const words = JSON.stringify(entries.map((e) => (e.kind === "message" ? [e.failure, e.later, e.body] : [e.title, e.lines, e.body])));
    expect(words).not.toMatch(/[0-9a-f]{8}-[0-9a-f]{4}-/i);
    expect(words).not.toMatch(/channel-not-live|allowance-exceeded|sms-keyword|opted-out|message_failed/);
  });
});
