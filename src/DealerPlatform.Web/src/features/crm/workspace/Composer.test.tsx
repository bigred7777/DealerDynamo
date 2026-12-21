import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { fakeMe } from "../../../test/fakeAccount";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { crmStore, exampleStore } from "../../../test/fixtures/crm";
import { consent, customer360, emailPoint, phonePoint } from "../../../test/fixtures/crmCustomers";
import {
  bay,
  bayReadOnly,
  harbor,
  historyMessage,
  leadOf,
  openWorkspace,
  template,
  workspaceCustomer,
  workspaceCustomerId,
  workspaceStoreId,
} from "../../../test/crmWorkspace";
import { appSettled } from "../../../test/settled";
import { useNavigate } from "react-router";
import { crmKeys } from "../crmKeys";

const composer = () => screen.getByRole("region", { name: "Write to the customer" });
const messageField = () => within(composer()).getByRole("textbox", { name: "Message" });
const toField = () => within(composer()).getByRole("combobox", { name: "To" });
const templateField = () => within(composer()).getByRole("combobox", { name: "Template" });
const sendButton = () => within(composer()).getByRole("button", { name: /^Send (text|email)$/ });
const chooseChannel = (user: ReturnType<typeof userEvent.setup>, name: "Text" | "Email") => user.click(within(composer()).getByRole("radio", { name }));
const historyList = () => screen.getByRole("list", { name: "Conversation and history" });
/** Types `text` at once (a long text typed key by key is slow). */
const paste = (text: string) => {
  fireEvent.change(messageField(), { target: { value: text } });
};

/** The toast says the message was queued (its words are in the toast and its announcer). */
const queued = () =>
  waitFor(() => {
    expect(screen.getAllByText("Message queued to send.").length).toBeGreaterThan(0);
  });

/** Everything kept in a browser storage, as one text. */
const storageText = (storage: Storage) =>
  Array.from({ length: storage.length }, (_, i) => {
    const key = storage.key(i) ?? "";
    return `${key}=${storage.getItem(key) ?? ""}`;
  }).join("\n");

/** Send is off for assistive technology and clicks, yet stays a focusable button (never natively disabled). */
function expectSendOff() {
  expect(sendButton()).toHaveAttribute("aria-disabled", "true");
  expect(sendButton()).not.toBeDisabled();
}

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

describe("Composer", () => {
  it("Starts_on_the_customer_s_preferred_channel_and_primary_point_and_says_which_store_sends", async () => {
    await openWorkspace();
    expect(composer()).toHaveTextContent("Sending from Example Motors");
    expect(within(composer()).getByRole("radio", { name: "Text" })).toBeChecked();
    expect(toField()).toHaveDisplayValue("Mobile (555) 010-0001");
    expect(composer()).toHaveTextContent("Agreed to texts on 12 Dec 2026");
    expect(sendButton()).toHaveTextContent("Send text");
    await noAxeViolations();
  });

  it("Prefers_email_when_the_customer_does", async () => {
    await openWorkspace({ customer: workspaceCustomer({ preferredContactMethod: "Email" }) });
    expect(within(composer()).getByRole("radio", { name: "Email" })).toBeChecked();
    expect(toField()).toHaveDisplayValue("Home customer1@example.com");
    expect(composer()).toHaveTextContent("No answer about email yet");
  });

  it("To_lists_only_the_customer_s_own_points_with_their_state", async () => {
    const user = userEvent.setup();
    await openWorkspace();
    expect(within(toField()).getAllByRole("option").map((o) => o.textContent)).toEqual([
      "Mobile (555) 010-0001",
      "Work (555) 010-0002, asked not to get texts",
      "Home (555) 010-0003",
    ]);
    // The chosen number agreed; another asked to stop: said, not blocked (consent is per number).
    expect(composer()).toHaveTextContent("This customer asked not to get texts at (555) 010-0002.");
    expect(sendButton()).not.toHaveAttribute("aria-disabled", "true");
    await chooseChannel(user, "Email");
    expect(within(toField()).getAllByRole("option").map((o) => o.textContent)).toEqual([
      "Home customer1@example.com",
      "Work customer2@example.com, bounced",
      "Other customer3@example.com, asked not to get email",
    ]);
    await noAxeViolations();
  });

  it("A_number_with_no_answer_says_so_offers_Record_agreement_and_lets_the_server_decide", async () => {
    const user = userEvent.setup();
    await openWorkspace();
    await user.selectOptions(toField(), "Home (555) 010-0003");
    expect(composer()).toHaveTextContent("No answer about texts yet");
    expect(within(composer()).getByRole("button", { name: "Record agreement" })).toBeInTheDocument();
    expect(sendButton()).not.toHaveAttribute("aria-disabled", "true");
  });

  it("An_opted_out_number_disables_Send_and_says_why_with_no_way_round", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.selectOptions(toField(), "Work (555) 010-0002, asked not to get texts");
    expectSendOff();
    expect(composer()).toHaveTextContent("This customer asked not to get texts at this number.");
    expect(composer()).toHaveTextContent("Only the customer can start texts again, by texting START to the store.");
    expect(within(composer()).queryByRole("button", { name: "Record agreement" })).not.toBeInTheDocument();
    expect(sendButton()).toHaveAccessibleDescription(/asked not to get texts at this number/);
    await user.type(messageField(), "Hello");
    await user.click(sendButton());
    expect(app.crm.sends).toHaveLength(0);
    await noAxeViolations();
  });

  it("An_opted_out_or_bounced_address_disables_Send_and_Open_Details_opens_Details", async () => {
    const user = userEvent.setup();
    await openWorkspace();
    await chooseChannel(user, "Email");
    await user.selectOptions(toField(), "Other customer3@example.com, asked not to get email");
    expectSendOff();
    expect(composer()).toHaveTextContent("This customer asked not to get email at this address.");
    await user.selectOptions(toField(), "Work customer2@example.com, bounced");
    expectSendOff();
    expect(composer()).toHaveTextContent("Email to this address bounced, so it was not sent.");
    await noAxeViolations();
    await user.click(within(composer()).getByRole("button", { name: "Open Details" }));
    expect(screen.getByRole("tab", { name: "Details" })).toHaveAttribute("aria-selected", "true");
  });

  it("No_phone_or_no_email_says_so", async () => {
    const user = userEvent.setup();
    await openWorkspace({ customer: customer360(1, { phones: [], emails: [] }) });
    expect(composer()).toHaveTextContent("This customer has no phone number. Add one under Details.");
    expect(within(composer()).queryByRole("button", { name: /^Send/ })).not.toBeInTheDocument();
    await chooseChannel(user, "Email");
    expect(composer()).toHaveTextContent("This customer has no email address. Add one under Details.");
    await noAxeViolations();
  });

  it("Sends_a_text_linked_to_the_acting_lead_then_says_queued_and_shows_it_in_the_history", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({ timeline: [historyMessage(1, 60)] });
    const reads = app.crm.state.messages.timelineReads;
    await user.type(messageField(), "Hi Jordan,{Enter}the car is ready.");
    await user.click(sendButton());
    await queued();
    expect(app.crm.sends).toEqual([
      {
        customerId: workspaceCustomerId,
        body: { channel: "Sms", contactPoint: "+15550100001", rooftopId: workspaceStoreId, leadId: leadOf(1).id, body: "Hi Jordan,\nthe car is ready." },
      },
    ]);
    expect(messageField()).toHaveValue("");
    expect(messageField()).toHaveFocus();
    const first = within(historyList()).getAllByRole("listitem")[0] as HTMLElement;
    await waitFor(() => {
      expect(first).toHaveTextContent("Hi Jordan,");
    });
    expect(first).toHaveTextContent("Queued");
    expect(first).toHaveTextContent("Sent by Dana Example");
    expect(app.crm.state.messages.timelineReads).toBeGreaterThan(reads);
    await noAxeViolations();
  });

  it("The_acting_lead_is_the_newest_open_lead_at_the_acting_store_or_none", async () => {
    const user = userEvent.setup();
    const older = leadOf(1, { receivedAt: "2026-12-10T15:00:00Z", status: "New" });
    const newer = leadOf(2, { receivedAt: "2026-12-12T15:00:00Z", status: "Working" });
    const closed = leadOf(3, { receivedAt: "2026-12-15T15:00:00Z", status: "Lost" });
    const elsewhere = leadOf(4, { receivedAt: "2026-12-16T15:00:00Z", rooftopId: harbor.rooftopId });
    const app = await openWorkspace({ customer: workspaceCustomer({ leads: [older, closed, newer, elsewhere] }) });
    await user.type(messageField(), "One");
    await user.click(sendButton());
    await queued();
    expect(app.crm.sends[0]?.body.leadId).toBe(newer.id);
  });

  it("With_no_open_lead_at_the_store_the_message_links_to_the_customer_alone", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({ customer: workspaceCustomer({ leads: [leadOf(1, { status: "Converted" })] }) });
    await user.type(messageField(), "One");
    await user.click(sendButton());
    await queued();
    expect(app.crm.sends[0]?.body).not.toHaveProperty("leadId");
  });

  it("A_template_for_the_store_and_channel_is_sent_by_its_id_with_no_body", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({
      templates: {
        [workspaceStoreId]: [
          template(1),
          template(2, { channel: "Email", name: "Price sheet", subject: "Your price for {{vehicle.model}}", body: "<p>Hello {{customer.firstName}},</p><p>Here it is.</p>" }),
        ],
      },
    });
    expect(within(templateField()).getAllByRole("option").map((o) => o.textContent)).toEqual(["Write my own", "Template 1"]);
    await user.selectOptions(templateField(), "Template 1");
    expect(composer()).toHaveTextContent("Hi [first name], this is [your name] at [store name].");
    expect(within(composer()).queryByRole("textbox", { name: "Message" })).not.toBeInTheDocument();
    await user.click(sendButton());
    await queued();
    expect(app.crm.sends[0]?.body).toEqual({ channel: "Sms", contactPoint: "+15550100001", rooftopId: workspaceStoreId, leadId: leadOf(1).id, templateId: template(1).id });
    // Email: only the store's email templates; the subject may be given, else the template's is used.
    await chooseChannel(user, "Email");
    expect(within(templateField()).getAllByRole("option").map((o) => o.textContent)).toEqual(["Write my own", "Price sheet"]);
    await user.selectOptions(templateField(), "Price sheet");
    expect(composer()).toHaveTextContent("Hello [first name],");
    expect(composer()).toHaveTextContent("Your price for [vehicle model]");
    await user.click(sendButton());
    await waitFor(() => {
      expect(app.crm.sends).toHaveLength(2);
    });
    expect(app.crm.sends[1]?.body).toEqual({ channel: "Email", contactPoint: "customer1@example.com", rooftopId: workspaceStoreId, leadId: leadOf(1).id, templateId: template(2).id });
    await user.selectOptions(templateField(), "Price sheet");
    await user.type(within(composer()).getByRole("textbox", { name: "Subject" }), "Your price");
    await user.click(sendButton());
    await waitFor(() => {
      expect(app.crm.sends).toHaveLength(3);
    });
    expect(app.crm.sends[2]?.body).toMatchObject({ templateId: template(2).id, subject: "Your price" });
    expect(app.crm.sends[2]?.body).not.toHaveProperty("body");
    await noAxeViolations();
  });

  it("A_typed_email_is_escaped_for_the_customer_s_inbox_and_shows_back_as_typed", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await chooseChannel(user, "Email");
    await user.type(within(composer()).getByRole("textbox", { name: "Subject" }), "Tom & Jerry");
    paste('Tom & Jerry <script>alert("x")</script>\nSee you.');
    await user.click(sendButton());
    await queued();
    expect(app.crm.sends[0]?.body).toEqual({
      channel: "Email",
      contactPoint: "customer1@example.com",
      rooftopId: workspaceStoreId,
      leadId: leadOf(1).id,
      subject: "Tom & Jerry",
      body: "Tom &amp; Jerry &lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt;<br>\nSee you.",
    });
    const first = within(historyList()).getAllByRole("listitem")[0] as HTMLElement;
    await waitFor(() => {
      expect(within(first).getByText((_, element) => element?.tagName === "P" && element.textContent === 'Tom & Jerry <script>alert("x")</script>\nSee you.')).toBeInTheDocument();
    });
    expect(document.querySelector("main script")).toBeNull();
  });

  it("A_message_over_the_limit_is_not_sent", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    paste("A".repeat(1601));
    expect(composer()).toHaveTextContent("1,601 of 1,600 characters");
    await user.click(sendButton());
    expect(await within(composer()).findByText("Shorten the message: at most 1,600 characters.")).toBeInTheDocument();
    expect(messageField()).toHaveAttribute("aria-invalid", "true");
    await user.click(sendButton());
    expect(app.crm.sends).toHaveLength(0);
    paste("");
    await user.click(sendButton());
    expect(await within(composer()).findByText("Type a message.")).toBeInTheDocument();
    expect(app.crm.sends).toHaveLength(0);
  });

  it.each([
    {
      name: "no-sender-address",
      refusal: { status: 409, slug: "no-sender-address" },
      title: "Example Motors cannot send texts yet.",
      next: "Only DealerDynamo support can set this up: email support@dealerdynamo.com.",
    },
    {
      name: "sms-no-optin",
      refusal: { status: 409, slug: "sms-no-optin", extensions: { reason: "sms-no-optin" } },
      title: "This customer has not agreed to get texts at this number.",
      next: "If they agreed when you spoke, record their consent, then send again.",
    },
    {
      name: "quiet-hours-no-common-window",
      refusal: { status: 409, slug: "quiet-hours-no-common-window", extensions: { reason: "quiet-hours-no-common-window" } },
      title: "Texts cannot reach this number at a time the store may send them.",
      next: "Send an email or call the customer instead.",
    },
    {
      name: "a consent rule not named",
      refusal: { status: 409, slug: "sms-requires-written-consent", extensions: { reason: "sms-requires-written-consent" } },
      title: "This message cannot be sent because of the customer's consent settings.",
      next: "Check the customer's consent under Details.",
    },
    {
      name: "too long once filled in",
      refusal: { status: 400, slug: "validation-failed", extensions: { errors: { body: ["At most 1600 characters after merge fields are filled in (including any opt-out footer)."] } } },
      title: "This text is longer than 1,600 characters with the customer's details filled in.",
      next: "Shorten it, then send again.",
    },
    {
      name: "503",
      refusal: { status: 503, slug: "service-unavailable", times: 1 },
      title: "It was not sent.",
      next: "DealerDynamo is busy. Try again in a minute.",
    },
  ])("A $name refusal says why and what to do next, and keeps the text", async ({ refusal, title, next }) => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    app.crm.state.messages.refuseSend = refusal;
    await user.type(messageField(), "Kept words");
    await user.click(sendButton());
    const alert = await within(composer()).findByRole("alert");
    expect(alert).toHaveTextContent(title);
    expect(alert).toHaveTextContent(next);
    expect(alert).not.toHaveTextContent("Kept words");
    expect(messageField()).toHaveValue("Kept words");
    expect(screen.queryAllByText("Message queued to send.")).toHaveLength(0);
    await noAxeViolations();
  });

  it("Server_refusals_from_the_customer_s_own_state", async () => {
    const user = userEvent.setup();
    // The page read an agreement the customer has since taken back by texting STOP.
    const app = await openWorkspace();
    (app.crm.state.customers.consents ??= {})["Sms:+15550100001"] = consent("Sms", "OptOut", "2026-12-18T14:00:00Z");
    await user.type(messageField(), "Hello");
    await user.click(sendButton());
    await within(composer()).findByRole("alert");
    // The customer is read again: the number now says they asked to stop, the refusal says so, and Send is off with no way round.
    await waitFor(() => {
      expect(composer()).toHaveTextContent("Asked not to get texts on 18 Dec 2026");
    });
    expect(within(composer()).getByRole("alert")).toHaveTextContent("This customer asked not to get texts at this number.");
    expectSendOff();
    expect(within(composer()).queryByRole("button", { name: "Record agreement" })).not.toBeInTheDocument();
  });

  it("Quiet_hours_names_the_earliest_time_in_store_time_for_a_viewer_in_another_zone", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({ viewerZone: "America/Los_Angeles" });
    app.crm.state.messages.quietUntil = "2026-12-19T13:00:00Z";
    await user.type(messageField(), "Hello");
    await user.click(sendButton());
    const alert = await within(composer()).findByRole("alert");
    expect(alert).toHaveTextContent("Texts cannot be sent to this customer right now.");
    expect(alert).toHaveTextContent("You can send it from 19 Dec 2026, 8:00 AM (Eastern Time). Nothing was queued, so send it again then.");
    expect(messageField()).toHaveValue("Hello");
    await noAxeViolations();
  });

  it("A_bounce_the_page_did_not_know_offers_Details_and_reads_the_customer_again", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await chooseChannel(user, "Email");
    const stored = app.crm.state.customers.customers[0]?.emails[0];
    if (stored !== undefined) stored.undeliverableAt = "2026-12-18T14:00:00Z";
    await user.type(messageField(), "Hello");
    await user.click(sendButton());
    const alert = await within(composer()).findByRole("alert");
    expect(alert).toHaveTextContent("Email to this address bounced, so it was not sent.");
    await waitFor(() => {
      expect(composer()).toHaveTextContent("Email bounced on 18 Dec 2026");
    });
    await user.click(within(alert).getByRole("button", { name: "Open Details" }));
    expect(screen.getByRole("tab", { name: "Details" })).toHaveAttribute("aria-selected", "true");
  });

  it("Record_agreement_after_a_no_consent_refusal_opens_the_consent_dialog", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.selectOptions(toField(), "Home (555) 010-0003");
    await user.type(messageField(), "Hello");
    await user.click(sendButton());
    const alert = await within(composer()).findByRole("alert");
    await user.click(within(alert).getByRole("button", { name: "Record agreement" }));
    const dialog = screen.getByRole("dialog");
    expect(dialog).toHaveTextContent("The customer told you they agree to get texts at (555) 010-0003.");
    await user.click(within(dialog).getByRole("button", { name: "Record their agreement" }));
    await waitFor(() => {
      expect(composer()).toHaveTextContent("Agreed to texts on 18 Dec 2026");
    });
    expect(messageField()).toHaveValue("Hello");
    await user.click(sendButton());
    await queued();
    expect(app.crm.sends.at(-1)?.body.contactPoint).toBe("+15550100003");
  });

  it("No_Record_agreement_without_customer_write", async () => {
    const user = userEvent.setup();
    const writer = crmStore({ ...exampleStore, permissions: ["customer.read", "lead.read", "lead.write"] });
    const app = await openWorkspace({ stores: [writer] });
    await user.selectOptions(toField(), "Home (555) 010-0003");
    expect(within(composer()).queryByRole("button", { name: "Record agreement" })).not.toBeInTheDocument();
    app.crm.state.messages.refuseSend = { status: 409, slug: "sms-no-optin", extensions: { reason: "sms-no-optin" } };
    await user.type(messageField(), "Hello");
    await user.click(sendButton());
    const alert = await within(composer()).findByRole("alert");
    expect(alert).toHaveTextContent("This customer has not agreed to get texts at this number.");
    expect(within(alert).queryByRole("button")).not.toBeInTheDocument();
  });

  it("A_double_click_sends_once", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.type(messageField(), "Once");
    expect(app.crm.state.messages.templateReads).toEqual([{ rooftopId: workspaceStoreId, channel: "Sms" }]);
    const held = app.crm.hold("POST", `/api/customers/${workspaceCustomerId}/messages`);
    // Two clicks in the same moment, before the busy button has rendered (as a quick double press or Enter twice can).
    act(() => {
      fireEvent.click(sendButton());
      fireEvent.click(sendButton());
    });
    await user.dblClick(sendButton());
    await held.arrived;
    expect(sendButton()).toHaveAttribute("aria-disabled", "true");
    await user.click(sendButton());
    held.release();
    await queued();
    await appSettled();
    expect(app.crm.sends).toHaveLength(1);
  });

  it("An_unclear_failure_keeps_the_text_says_we_could_not_tell_and_reads_the_history_again", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    app.crm.state.messages.dropSend = true;
    const reads = app.crm.state.messages.timelineReads;
    await user.type(messageField(), "Maybe sent");
    await user.click(sendButton());
    const alert = await within(composer()).findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether this was sent.");
    expect(alert).toHaveTextContent("Check the history before you send it again.");
    expect(messageField()).toHaveValue("Maybe sent");
    await waitFor(() => {
      expect(app.crm.state.messages.timelineReads).toBeGreaterThan(reads);
    });
  });

  it("The_history_is_read_again_10_and_60_seconds_after_a_send", async () => {
    // No real wait: the timers the composer sets are caught as they are set and run by hand.
    const timers = vi.spyOn(window, "setTimeout");
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.type(messageField(), "Hello");
    await user.click(sendButton());
    await queued();
    await appSettled();
    const rereads = timers.mock.calls.filter(([, delay]) => delay === 10_000 || delay === 60_000);
    expect(rereads.map(([, delay]) => delay)).toEqual([10_000, 60_000]);
    timers.mockRestore();
    const after = app.crm.state.messages.timelineReads;
    // The acting lead is read again too: the sending job records its first response later, with no push (Task 13).
    const lead = crmKeys.lead(leadOf(1).id);
    for (const [index, [run]] of rereads.entries()) {
      app.queryClient.setQueryData(lead, { seeded: index });
      act(() => {
        (run as () => void)();
      });
      await waitFor(() => {
        expect(app.crm.state.messages.timelineReads).toBe(after + index + 1);
      });
      expect(app.queryClient.getQueryState(lead)?.isInvalidated).toBe(true);
    }
  });

  // Final review B-I1 (a): the sending job stamps the lead's first response within seconds; the acting lead is read again at 2 and 5
  // seconds too (the history only at 10 and 60), so the lead page's next change usually carries the new version.
  it("The_acting_lead_is_read_again_2_and_5_seconds_after_a_send_without_the_history", async () => {
    const timers = vi.spyOn(window, "setTimeout");
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.type(messageField(), "Hello");
    await user.click(sendButton());
    await queued();
    await appSettled();
    const early = timers.mock.calls.filter(([, delay]) => delay === 2_000 || delay === 5_000);
    expect(early.map(([, delay]) => delay)).toEqual([2_000, 5_000]);
    timers.mockRestore();
    const reads = app.crm.state.messages.timelineReads;
    const lead = crmKeys.lead(leadOf(1).id);
    for (const [index, [run]] of early.entries()) {
      app.queryClient.setQueryData(lead, { seeded: index });
      act(() => {
        (run as () => void)();
      });
      expect(app.queryClient.getQueryState(lead)?.isInvalidated).toBe(true);
    }
    await appSettled();
    expect(app.crm.state.messages.timelineReads).toBe(reads);
  });

  it("What_was_typed_survives_a_tab_switch_a_live_re_read_and_a_store_switch", async () => {
    const user = userEvent.setup();
    const harborWriter = crmStore({ ...harbor });
    const bayWriter = crmStore({ ...bay });
    const customer = workspaceCustomer({ leads: [] });
    const app = await openWorkspace({
      stores: [bayWriter, harborWriter],
      customer,
      templates: { [bay.rooftopId]: [template(1)], [harbor.rooftopId]: [template(2)] },
    });
    await user.type(messageField(), "Half written");
    await user.click(screen.getByRole("tab", { name: "Details" }));
    await user.click(screen.getByRole("tab", { name: "History" }));
    expect(messageField()).toHaveValue("Half written");
    await waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    act(() => {
      const payload = { messageId: historyMessage(9, 0).id, customerId: customer.id, rooftopId: bay.rooftopId, assignedUserId: fakeMe.userId };
      fakeRealtime().emitCrm("notify", "crm.message.received", payload);
      fakeRealtime().emitCrm("assigned", "crm.message.received", payload);
    });
    await appSettled();
    expect(messageField()).toHaveValue("Half written");
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    await waitFor(() => {
      expect(composer()).toHaveTextContent("Sending from Harbor Motors");
    });
    expect(messageField()).toHaveValue("Half written");
    await waitFor(() => {
      expect(within(templateField()).getAllByRole("option").map((o) => o.textContent)).toEqual(["Write my own", "Template 2"]);
    });
    await user.click(sendButton());
    await queued();
    expect(app.crm.sends[0]?.body.rooftopId).toBe(harbor.rooftopId);
  });

  it("two stores: lead.write at Store A only, acting for Store B shows no composer and the reason, and no request is sent", async () => {
    // Bay Motors (read only there) is first by name, so it is the store selected on arrival.
    const app = await openWorkspace({ stores: [harbor, bayReadOnly], templates: { [harbor.rooftopId]: [template(1)] } });
    expect(screen.queryByRole("region", { name: "Write to the customer" })).not.toBeInTheDocument();
    expect(screen.getByText("You cannot write to customers for Bay Motors. Ask a manager if you need to.")).toBeInTheDocument();
    expect(screen.getByText("You can write from another of your stores: choose it under Store at the top of the page.")).toBeInTheDocument();
    await appSettled();
    expect(app.crm.sends).toHaveLength(0);
    expect(app.crm.state.messages.templateReads).toHaveLength(0);
    await noAxeViolations();
  });

  it("Message_text_never_reaches_the_console_or_stays_in_a_finished_send", async () => {
    const spies = (["log", "info", "warn", "error", "debug", "trace"] as const).map((name) => vi.spyOn(console, name));
    const user = userEvent.setup();
    const app = await openWorkspace();
    await user.type(messageField(), "Secret words 4471");
    app.crm.state.messages.refuseSend = { status: 409, slug: "no-sender-address" };
    await user.click(sendButton());
    await within(composer()).findByRole("alert");
    await user.click(sendButton());
    await queued();
    await appSettled();
    for (const spy of spies) {
      expect(spy).not.toHaveBeenCalled();
      spy.mockRestore();
    }
    const kept = app.queryClient.getMutationCache().getAll().map((m) => JSON.stringify(m.state.variables ?? null));
    expect(kept.join()).not.toContain("4471");
    expect(storageText(sessionStorage) + storageText(localStorage)).not.toContain("4471");
    expect(app.location()).not.toContain("4471");
  });

  it("A_store_with_no_time_zone_still_answers_quiet_hours_in_the_viewer_s_zone", async () => {
    const user = userEvent.setup();
    const noZone = crmStore({ ...exampleStore, timeZone: "" });
    const app = await openWorkspace({ stores: [noZone], viewerZone: "America/Chicago", customer: workspaceCustomer({ phones: [phonePoint(1, { consents: [consent("Sms", "OptIn")] })], emails: [emailPoint(1)] }) });
    app.crm.state.messages.quietUntil = "2026-12-19T14:00:00Z";
    await user.type(messageField(), "Hello");
    await user.click(sendButton());
    expect(await within(composer()).findByRole("alert")).toHaveTextContent("You can send it from 19 Dec 2026, 8:00 AM (Central Time).");
  });
  it("A_refusal_is_cleared_when_the_store_changes_and_the_draft_is_kept", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace({
      stores: [crmStore({ ...bay }), crmStore({ ...harbor })],
      customer: workspaceCustomer({ leads: [] }),
      crm: { senders: { [bay.rooftopId]: ["Email"] } },
    });
    await user.type(messageField(), "Half written");
    await user.click(sendButton());
    expect(await within(composer()).findByRole("alert")).toHaveTextContent("Bay Motors cannot send texts yet.");
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    await waitFor(() => {
      expect(composer()).toHaveTextContent("Sending from Harbor Motors");
    });
    expect(within(composer()).queryByRole("alert")).not.toBeInTheDocument();
    expect(composer()).not.toHaveTextContent("cannot send texts yet");
    expect(messageField()).toHaveValue("Half written");
    expect(messageField()).not.toHaveAttribute("aria-invalid", "true");
    expect(app.crm.sends).toHaveLength(1);
    await noAxeViolations();
  });

  it("A_field_error_is_cleared_when_the_store_changes", async () => {
    const user = userEvent.setup();
    await openWorkspace({ stores: [crmStore({ ...bay }), crmStore({ ...harbor })], customer: workspaceCustomer({ leads: [] }) });
    await user.click(sendButton());
    expect(await within(composer()).findByText("Type a message.")).toBeInTheDocument();
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Motors");
    await waitFor(() => {
      expect(composer()).toHaveTextContent("Sending from Harbor Motors");
    });
    expect(within(composer()).queryByText("Type a message.")).not.toBeInTheDocument();
  });

  it("Send_keeps_focus_and_is_aria_disabled_when_a_refusal_turns_it_off", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    (app.crm.state.customers.consents ??= {})["Sms:+15550100001"] = consent("Sms", "OptOut", "2026-12-18T14:00:00Z");
    await user.type(messageField(), "Hello");
    await user.click(sendButton());
    await within(composer()).findByRole("alert");
    await waitFor(() => {
      expect(sendButton()).toHaveAttribute("aria-disabled", "true");
    });
    expect(sendButton()).not.toBeDisabled();
    expect(sendButton()).toHaveFocus();
    expect(sendButton()).toHaveAccessibleDescription(/asked not to get texts at this number/);
    await user.click(sendButton());
    await user.keyboard("{Enter}");
    await appSettled();
    expect(app.crm.sends).toHaveLength(1);
    await noAxeViolations();
  });

  it.each([
    { status: 500, raw: true },
    { status: 502, raw: true },
    { status: 504, raw: true },
    { status: 502, raw: false },
  ])("A $status answer that may come after the send says we could not tell and reads the history again", async ({ status, raw }) => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    app.crm.state.messages.refuseSend = { status, slug: "internal-error", raw };
    const reads = app.crm.state.messages.timelineReads;
    await user.type(messageField(), "Maybe sent");
    await user.click(sendButton());
    const alert = await within(composer()).findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether this was sent.");
    expect(alert).toHaveTextContent("Check the history before you send it again.");
    expect(alert).not.toHaveTextContent("It was not sent.");
    expect(messageField()).toHaveValue("Maybe sent");
    await waitFor(() => {
      expect(app.crm.state.messages.timelineReads).toBeGreaterThan(reads);
    });
  });

  it("An_email_is_measured_as_it_is_sent_escaped", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await chooseChannel(user, "Email");
    // 20,001 characters typed; 100,005 once "&" is written "&amp;" for the inbox.
    paste("&".repeat(20_001));
    expect(composer()).toHaveTextContent("100,005 of 100,000 characters");
    await user.click(sendButton());
    expect(await within(composer()).findByText("Shorten the message: at most 100,000 characters.")).toBeInTheDocument();
    expect(app.crm.sends).toHaveLength(0);
  });

  it("After_a_template_send_focus_is_on_the_message_field", async () => {
    const user = userEvent.setup();
    await openWorkspace({ templates: { [workspaceStoreId]: [template(1)] } });
    await waitFor(() => {
      expect(within(templateField()).getAllByRole("option")).toHaveLength(2);
    });
    await user.selectOptions(templateField(), "Template 1");
    await user.click(sendButton());
    await queued();
    await waitFor(() => {
      expect(messageField()).toHaveFocus();
    });
  });

  it("A_subject_too_long_puts_focus_on_Subject", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    await chooseChannel(user, "Email");
    const subject = within(composer()).getByRole("textbox", { name: "Subject" });
    fireEvent.change(subject, { target: { value: "S".repeat(201) } });
    paste("Hello");
    await user.click(sendButton());
    expect(await within(composer()).findByText("Shorten the subject: at most 200 characters.")).toBeInTheDocument();
    expect(subject).toHaveFocus();
    expect(app.crm.sends).toHaveLength(0);
  });

  it("No_next_step_is_offered_until_the_customer_read_after_a_refusal_settles", async () => {
    const user = userEvent.setup();
    const app = await openWorkspace();
    app.crm.state.messages.refuseSend = { status: 409, slug: "sms-no-optin", extensions: { reason: "sms-no-optin" } };
    await user.selectOptions(toField(), "Home (555) 010-0003");
    const held = app.crm.hold("GET", `/api/customers/${workspaceCustomerId}`);
    await user.type(messageField(), "Hello");
    await user.click(sendButton());
    const alert = await within(composer()).findByRole("alert");
    await held.arrived;
    expect(within(alert).queryByRole("button")).not.toBeInTheDocument();
    held.release();
    expect(await within(alert).findByRole("button", { name: "Record agreement" })).toBeInTheDocument();
  });

  it("One_customer_s_draft_never_appears_on_another_customer_s_page", async () => {
    const user = userEvent.setup();
    const other = customer360(2, { leads: [] });
    function GoToOther() {
      const navigate = useNavigate();
      return (
        <button type="button" onClick={() => void navigate(`/crm/customers/${other.id}`)}>
          Test: other customer
        </button>
      );
    }
    const app = await openWorkspace({ extra: <GoToOther /> });
    app.crm.state.customers.customers.push(other);
    await user.type(messageField(), "For customer one only");
    await user.click(screen.getByRole("button", { name: "Test: other customer" }));
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1 })).toHaveTextContent(other.firstName ?? "");
    });
    await screen.findByRole("region", { name: "Write to the customer" });
    expect(messageField()).toHaveValue("");
    expect(document.body.textContent).not.toContain("For customer one only");
  });
});
