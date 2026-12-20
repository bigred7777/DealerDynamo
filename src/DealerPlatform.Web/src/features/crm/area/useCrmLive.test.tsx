import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaResult } from "../../../test/crmArea";
import { fakeMe } from "../../../test/fakeAccount";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { crmId, crmStore, crmStoreIds, exampleStore, salespersonCodes } from "../../../test/fixtures/crm";
import { appSettled } from "../../../test/settled";
import { crmKeys } from "../crmKeys";
import type { MeRooftop } from "../crmTypes";

const store = exampleStore.rooftopId;
const otherStore = crmId("d9", 9);
const leadId = crmId("f1", 1);
const secondLead = crmId("f1", 2);
const customerId = crmId("f2", 1);
const messageId = crmId("f3", 1);
const colleague = crmId("b0", 7);

const toasts = () => screen.queryByRole("region", { name: "Notifications" });
/** The toasts showing (the visible list's items). */
const toastItems = async () => within(await screen.findByRole("region", { name: "Notifications" })).getAllByRole("listitem");
const advance = (ms: number) =>
  act(async () => {
    await vi.advanceTimersByTimeAsync(ms);
  });

/** My day open and the connection up, with the number of My day reads so far. */
async function openArea(stores?: MeRooftop[]): Promise<CrmAreaResult> {
  const app = renderCrmArea("/crm", stores === undefined ? {} : { stores });
  expect(await screen.findByRole("heading", { level: 1, name: "My day" })).toBeInTheDocument();
  await waitFor(() => {
    expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
  });
  await appSettled();
  return app;
}

/** The server's two sends for an event that names this person: `notify` to everyone, then `assigned` to them. */
function sendToMe(type: string, payload: object) {
  act(() => {
    fakeRealtime().emitCrm("notify", type, payload);
    fakeRealtime().emitCrm("assigned", type, payload);
  });
}

function sendToEveryone(type: string, payload: object) {
  act(() => {
    fakeRealtime().emitCrm("notify", type, payload);
  });
}

const assignment = (lead = leadId, extra: object = {}) => ({ leadId: lead, customerId, rooftopId: store, assignedUserId: fakeMe.userId, bdcUserId: null, ...extra });

describe("useCrmLive", () => {
  beforeEach(() => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it("a personal lead assignment shows the toast with a link to the lead and re-reads My day", async () => {
    const app = await openArea();
    expect(app.crm.myDayReads()).toBe(1);
    sendToMe("crm.lead.assigned", assignment());
    const region = within(await screen.findByRole("region", { name: "Notifications" }));
    expect(region.getByText("New lead assigned to you")).toBeInTheDocument();
    expect(region.getByRole("link", { name: "Open the lead" })).toHaveAttribute("href", `/crm/leads/${leadId}`);
    // Read at once, so the list shows what the toast says; the notify copy of the same event adds no second read.
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(2);
    });
    await advance(16_000);
    expect(app.crm.myDayReads()).toBe(2);
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("a lead I entered myself re-reads My day without a toast", async () => {
    const app = await openArea();
    sendToMe("crm.lead.assigned", assignment(leadId, { actorUserId: fakeMe.userId.toUpperCase() }));
    await advance(50);
    expect(toasts()).not.toBeInTheDocument();
    await advance(5000);
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(2);
    });
  });

  it("a lead a manager assigned to me shows the toast", async () => {
    await openArea();
    sendToMe("crm.lead.assigned", assignment(leadId, { actorUserId: colleague }));
    expect(await screen.findByRole("region", { name: "Notifications" })).toHaveTextContent("New lead assigned to you");
  });

  it("a reply to my customer shows \"A customer replied\" with a link to the customer", async () => {
    const app = await openArea();
    sendToMe("crm.message.received", { messageId, customerId, rooftopId: store, assignedUserId: fakeMe.userId });
    const region = within(await screen.findByRole("region", { name: "Notifications" }));
    expect(region.getByText("A customer replied")).toBeInTheDocument();
    expect(region.getByRole("link", { name: "Open the customer" })).toHaveAttribute("href", `/crm/customers/${customerId}`);
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(2);
    });
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("a push for a store I cannot see shows nothing and re-reads nothing", async () => {
    const app = await openArea();
    // A list kept from earlier (an appointments page): its key has no store, so only the store check keeps it fresh.
    const kept = [...crmKeys.appointmentLists(), { day: "2026-12-18" }];
    app.queryClient.setQueryData(kept, []);
    sendToMe("crm.lead.assigned", { ...assignment(), rooftopId: otherStore });
    sendToMe("crm.message.received", { messageId, customerId, rooftopId: otherStore, assignedUserId: fakeMe.userId });
    sendToEveryone("crm.appointment.scheduled", { appointmentId: messageId, rooftopId: otherStore });
    await advance(50);
    expect(toasts()).not.toBeInTheDocument();
    await advance(16_000);
    await appSettled();
    expect(app.crm.myDayReads()).toBe(1);
    expect(app.queryClient.getQueryState(kept)?.isInvalidated).toBe(false);
  });

  it("a malformed push shows nothing and re-reads nothing", async () => {
    const app = await openArea();
    // No lead id on a lead event, no customer on a reply, a store that is not a GUID.
    sendToMe("crm.lead.assigned", { customerId, rooftopId: store });
    sendToMe("crm.message.received", { messageId, rooftopId: store });
    sendToEveryone("crm.lead.created", { leadId, rooftopId: "Example Motors" });
    await advance(50);
    expect(toasts()).not.toBeInTheDocument();
    await advance(16_000);
    await appSettled();
    expect(app.crm.myDayReads()).toBe(1);
  });

  it("a tenant-wide notify re-reads the lists after the pause, without a toast", async () => {
    const app = await openArea();
    sendToEveryone("crm.lead.created", { leadId, customerId, rooftopId: store });
    sendToEveryone("crm.lead.assigned", { ...assignment(), assignedUserId: colleague });
    await advance(50);
    expect(toasts()).not.toBeInTheDocument();
    await advance(3950);
    expect(app.crm.myDayReads()).toBe(1);
    await advance(1000);
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(2);
    });
    await advance(16_000);
    expect(app.crm.myDayReads()).toBe(2);
  });

  it("a burst of pushes reads once, after the last one", async () => {
    const app = await openArea();
    for (let n = 1; n <= 4; n += 1) {
      sendToEveryone("crm.appointment.changed", { appointmentId: crmId("f4", n), rooftopId: store });
      await advance(1000);
    }
    expect(app.crm.myDayReads()).toBe(1);
    await advance(4000);
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(2);
    });
    await advance(16_000);
    expect(app.crm.myDayReads()).toBe(2);
  });

  it("toasts in a burst read at once only once in 5 seconds, the rest after the pause", async () => {
    const app = await openArea();
    sendToMe("crm.lead.assigned", assignment(leadId));
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(2);
    });
    await advance(1000);
    sendToMe("crm.lead.assigned", assignment(secondLead));
    sendToMe("crm.message.received", { messageId, customerId, rooftopId: store, assignedUserId: fakeMe.userId });
    // Three toasts, one immediate read: the other two wait for the pause.
    await waitFor(async () => {
      expect(await toastItems()).toHaveLength(3);
    });
    await advance(4000);
    expect(app.crm.myDayReads()).toBe(2);
    await advance(1000);
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(3);
    });
    await advance(16_000);
    expect(app.crm.myDayReads()).toBe(3);
  });

  it("the same assignment twice toasts once", async () => {
    await openArea();
    sendToMe("crm.lead.assigned", assignment());
    expect(await toastItems()).toHaveLength(1);
    await advance(2000);
    sendToMe("crm.lead.assigned", assignment());
    await advance(10);
    expect(await toastItems()).toHaveLength(1);
  });

  it("no lead toast for a person who cannot read leads at that store", async () => {
    const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors", permissions: ["customer.read"] });
    const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", permissions: salespersonCodes });
    await openArea([harbor, bay]);
    sendToMe("crm.lead.assigned", { ...assignment(), rooftopId: crmStoreIds.harbor });
    await advance(50);
    expect(toasts()).not.toBeInTheDocument();
  });

  it("reconnecting re-reads every CRM list once; the first connect reads nothing extra", async () => {
    const app = await openArea();
    await advance(16_000);
    expect(app.crm.myDayReads()).toBe(1);
    act(() => {
      fakeRealtime().drop();
    });
    act(() => {
      fakeRealtime().restore();
      fakeRealtime().retryNow();
    });
    await waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    await advance(4000);
    expect(app.crm.myDayReads()).toBe(1);
    await advance(1000);
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(2);
    });
    await advance(16_000);
    expect(app.crm.myDayReads()).toBe(2);
  });

  it("leaving the CRM area closes its toasts and hears no more pushes", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    const app = await openArea();
    sendToMe("crm.lead.assigned", assignment());
    expect(await screen.findByRole("region", { name: "Notifications" })).toBeInTheDocument();
    await user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: /^Chat/ }));
    await waitFor(() => {
      expect(app.location()).toBe("/chat");
    });
    expect(toasts()).not.toBeInTheDocument();
    sendToMe("crm.lead.assigned", assignment(secondLead));
    await advance(50);
    expect(toasts()).not.toBeInTheDocument();
  });

  it("no customer data from a push reaches the console", async () => {
    const calls = (["log", "info", "warn", "error", "debug"] as const).map((name) => vi.spyOn(console, name));
    await openArea();
    sendToMe("crm.message.received", {
      messageId,
      customerId,
      rooftopId: store,
      assignedUserId: fakeMe.userId,
      customerName: "Jordan Sample",
      body: "Is the blue one still there?",
      phone: "+15550100123",
    });
    const region = await screen.findByRole("region", { name: "Notifications" });
    expect(region).not.toHaveTextContent(/Jordan Sample|blue one|5550100123/);
    await advance(6000);
    const said = calls.flatMap((spy) => spy.mock.calls.flat().map((arg) => String(arg)));
    expect(said.filter((text) => /Jordan Sample|blue one|5550100123/.test(text))).toEqual([]);
    const kept = Array.from({ length: sessionStorage.length }, (_, index) => sessionStorage.getItem(sessionStorage.key(index) ?? "") ?? "");
    expect(kept.filter((value) => /Jordan Sample|blue one|5550100123/.test(value))).toEqual([]);
  });
});
