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
import type { CrmNudge } from "../../../api/realtime";
import { liveKeysFor, liveToastRepeatMs, liveTwinDropMs } from "./useCrmLive";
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

/** The area's clock in tests that move it: `clock.at` milliseconds after 18 Dec 2026 10:00 AM Eastern. */
const clock = { at: 0 };
const movingNow = () => new Date(Date.parse("2026-12-18T15:00:00Z") + clock.at);

/** My day open and the connection up, with the number of My day reads so far. */
async function openArea(stores?: MeRooftop[], now?: () => Date): Promise<CrmAreaResult> {
  const app = renderCrmArea("/crm", { ...(stores === undefined ? {} : { stores }), ...(now === undefined ? {} : { now }) });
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

const appointmentId = crmId("f4", 1);
const opportunityId = crmId("f5", 1);
const nudge = (type: CrmNudge["type"], ids: Partial<CrmNudge> = {}): CrmNudge => ({ type, personal: false, rooftopId: store, ...ids });

describe("liveKeysFor", () => {
  const leadKeys = [crmKeys.myDay(store), crmKeys.leadLists(store), crmKeys.lead(leadId)];
  it.each([
    { type: "crm.lead.created", ids: { leadId, customerId }, keys: leadKeys },
    { type: "crm.lead.unassigned", ids: { leadId, customerId }, keys: leadKeys },
    {
      type: "crm.lead.assigned",
      ids: { leadId, customerId },
      keys: [...leadKeys, crmKeys.taskLists(), crmKeys.opportunityRecords(), crmKeys.customer(customerId)],
    },
    { type: "crm.lead.assigned", ids: { leadId }, keys: [...leadKeys, crmKeys.taskLists(), crmKeys.opportunityRecords()] },
    { type: "crm.lead.sla_breached", ids: { leadId }, keys: [crmKeys.leadLists(store), crmKeys.lead(leadId)] },
    {
      type: "crm.opportunity.status_changed",
      ids: { customerId, opportunityId },
      keys: [crmKeys.customer(customerId), crmKeys.opportunity(opportunityId), crmKeys.leadRecords()],
    },
    { type: "crm.message.received", ids: { customerId }, keys: [crmKeys.myDay(store), crmKeys.timeline(customerId)] },
    { type: "crm.appointment.scheduled", ids: { appointmentId }, keys: [crmKeys.appointmentLists(), crmKeys.myDay(store)] },
    { type: "crm.appointment.changed", ids: { appointmentId }, keys: [crmKeys.appointmentLists(), crmKeys.myDay(store)] },
  ] as const)("$type with $ids makes exactly its queries stale", ({ type, ids, keys }) => {
    expect(liveKeysFor(nudge(type, ids))).toEqual(keys);
  });

  it.each([
    { type: "crm.lead.created", ids: { customerId } },
    { type: "crm.lead.unassigned", ids: { customerId } },
    { type: "crm.lead.assigned", ids: { customerId } },
    { type: "crm.lead.sla_breached", ids: { customerId } },
    { type: "crm.opportunity.status_changed", ids: { customerId } },
    { type: "crm.opportunity.status_changed", ids: { opportunityId } },
    { type: "crm.message.received", ids: { leadId } },
    { type: "crm.appointment.scheduled", ids: { leadId } },
    { type: "crm.appointment.changed", ids: { customerId } },
  ] as const)("$type without the id it needs ($ids only) is dropped", ({ type, ids }) => {
    expect(liveKeysFor(nudge(type, ids))).toBeUndefined();
  });

  it("the prefixes reach the lists they stand for, and only those", () => {
    const starts = (prefix: readonly unknown[], key: readonly unknown[]) => JSON.stringify(key.slice(0, prefix.length)) === JSON.stringify(prefix);
    expect(starts(crmKeys.leadLists(store), crmKeys.leads(store, { status: "New" }))).toBe(true);
    expect(starts(crmKeys.leadLists(store), crmKeys.leads(otherStore, {}))).toBe(false);
    expect(starts(crmKeys.leadRecords(), crmKeys.lead(leadId))).toBe(true);
    expect(starts(crmKeys.leadRecords(), crmKeys.leads(store, {}))).toBe(false);
    expect(starts(crmKeys.taskLists(), crmKeys.tasks({ mine: true }))).toBe(true);
    expect(starts(crmKeys.appointmentLists(), crmKeys.appointments({ day: "2026-12-18" }))).toBe(true);
    expect(starts(crmKeys.all, crmKeys.customer(customerId))).toBe(true);
  });
});

describe("useCrmLive", () => {
  beforeEach(() => {
    clock.at = 0;
    // Real time is let through (the testing library's waits need it), so a fake clock can run ahead of what a test advanced by however
    // long the machine took. Final review C m4: every "not yet" check sits at most half way into the 5-second pause, so a slow machine
    // has 2.5 seconds of margin and never fails a check falsely (and a fast one cannot pass one falsely: the reads happen at 5 seconds).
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
    await advance(2450);
    expect(app.crm.myDayReads()).toBe(1);
    await advance(2500);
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
    await advance(2500);
    expect(app.crm.myDayReads()).toBe(2);
    await advance(2500);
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

  it("the same assignment toasts again after a minute, and not a moment before", async () => {
    await openArea(undefined, movingNow);
    sendToMe("crm.lead.assigned", assignment());
    expect(await toastItems()).toHaveLength(1);
    clock.at = liveToastRepeatMs - 1;
    sendToMe("crm.lead.assigned", assignment());
    await advance(10);
    expect(await toastItems()).toHaveLength(1);
    clock.at = liveToastRepeatMs + 1;
    sendToMe("crm.lead.assigned", assignment());
    await waitFor(async () => {
      expect(await toastItems()).toHaveLength(2);
    });
  });

  it("an assignment whose personal copy arrives first reads My day once", async () => {
    const app = await openArea();
    act(() => {
      fakeRealtime().emitCrm("assigned", "crm.lead.assigned", assignment());
    });
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(2);
    });
    act(() => {
      fakeRealtime().emitCrm("notify", "crm.lead.assigned", assignment());
    });
    await advance(16_000);
    await appSettled();
    expect(app.crm.myDayReads()).toBe(2);
  });

  it("a later push about the same record is read again once the twin window is over", async () => {
    const app = await openArea(undefined, movingNow);
    act(() => {
      fakeRealtime().emitCrm("assigned", "crm.lead.assigned", assignment());
    });
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(2);
    });
    clock.at = liveTwinDropMs;
    sendToEveryone("crm.lead.assigned", { ...assignment(), assignedUserId: colleague });
    await advance(16_000);
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(3);
    });
  });

  it("a reassignment of the same lead to a colleague within the twin window is read, not dropped as a twin", async () => {
    const app = await openArea(undefined, movingNow);
    act(() => {
      fakeRealtime().emitCrm("assigned", "crm.lead.assigned", assignment());
    });
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(2);
    });
    // One second later a manager gives the lead to a colleague: another event about the same lead, with another assignee.
    clock.at = 1000;
    sendToEveryone("crm.lead.assigned", { ...assignment(), assignedUserId: colleague });
    await advance(16_000);
    await waitFor(() => {
      expect(app.crm.myDayReads()).toBe(3);
    });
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
    await advance(2500);
    expect(app.crm.myDayReads()).toBe(1);
    await advance(2500);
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
