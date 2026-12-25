import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaResult } from "../../../test/crmArea";
import { fakeMe } from "../../../test/fakeAccount";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { crmId, crmStore, crmStoreIds, exampleStore, salespersonCodes } from "../../../test/fixtures/crm";
import { maxOpenVisits, visitOf } from "../../../test/fixtures/crmShowroom";
import { ReadMeAgain } from "../../../test/ReadMeAgain";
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
  const app = renderCrmArea("/crm", { extra: <ReadMeAgain />, ...(stores === undefined ? {} : { stores }), ...(now === undefined ? {} : { now }) });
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
const visitId = crmId("f6", 1);
const secondVisit = crmId("f6", 2);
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
    { type: "crm.upqueue.changed", ids: {}, keys: [crmKeys.upQueue(store)] },
    { type: "crm.showroom.visit_started", ids: { visitId }, keys: [crmKeys.upQueue(store), crmKeys.openVisits(store), crmKeys.showroomBoards(store)] },
    { type: "crm.showroom.visit_ended", ids: { visitId }, keys: [crmKeys.upQueue(store), crmKeys.openVisits(store), crmKeys.showroomBoards(store)] },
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
    { type: "crm.showroom.visit_started", ids: { salespersonId: colleague } },
    { type: "crm.showroom.visit_ended", ids: { salespersonId: colleague } },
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
    expect(starts(crmKeys.showroomBoards(store), crmKeys.showroomBoard(store, "2026-12-17"))).toBe(true);
    expect(starts(crmKeys.showroomBoards(store), crmKeys.showroomBoard(otherStore, "2026-12-17"))).toBe(false);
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

describe("You're up", () => {
  const youAreUp = "You're up: a customer is waiting in the showroom.";
  const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
  const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" });
  const started = (extra: object = {}) => ({ visitId, rooftopId: store, salespersonId: fakeMe.userId, actorUserId: colleague, ...extra });
  const begin = (extra: object = {}) => {
    sendToMe("crm.showroom.visit_started", started(extra));
  };
  const end = (visit: string, rooftopId = store) => {
    sendToEveryone("crm.showroom.visit_ended", { visitId: visit, rooftopId, salespersonId: fakeMe.userId });
  };
  const link = () => screen.getByRole("link", { name: "Open the showroom" });
  const typist = () => userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
  const storeChoice = () => screen.getByRole("combobox", { name: "Store" });
  const keptStore = () => sessionStorage.getItem(`dd.crm.store.${fakeMe.userId.toLowerCase()}`);
  const readMe = () => {
    act(() => {
      screen.getByText("Test: read who I am again").click();
    });
  };
  const noToast = async () => {
    await advance(50);
    expect(toasts()).not.toBeInTheDocument();
  };

  beforeEach(() => {
    clock.at = 0;
    vi.useFakeTimers({ shouldAdvanceTime: true });
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it("says so with a link to the showroom when someone else logged the visit, and takes no focus", async () => {
    await openArea();
    const before = document.activeElement;
    begin();
    const region = within(await screen.findByRole("region", { name: "Notifications" }));
    expect(region.getByText(youAreUp)).toBeInTheDocument();
    expect(link()).toHaveAttribute("href", "/crm/showroom");
    expect(document.activeElement).toBe(before);
    expect(await toastItems()).toHaveLength(1);
    await appSettled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("says so when nobody is named as having logged it", async () => {
    await openArea();
    begin({ actorUserId: null });
    expect(await screen.findByRole("region", { name: "Notifications" })).toHaveTextContent(youAreUp);
  });

  // Review Focus 5.
  it("says nothing of a visit I logged myself", async () => {
    await openArea();
    begin({ actorUserId: fakeMe.userId.toUpperCase() });
    await noToast();
  });

  it("says nothing for the copy everyone gets", async () => {
    await openArea();
    sendToEveryone("crm.showroom.visit_started", started());
    await noToast();
  });

  it("says nothing for a store I cannot see, and reads nothing", async () => {
    const app = await openArea();
    begin({ rooftopId: otherStore });
    await noToast();
    await advance(16_000);
    expect(app.crm.showroomRequests).toEqual([]);
  });

  it("says nothing when it names somebody else, or nobody", async () => {
    await openArea();
    begin({ salespersonId: colleague, actorUserId: null });
    begin({ salespersonId: null, visitId: secondVisit });
    await noToast();
  });

  it("says nothing without lead.read at that store", async () => {
    await openArea([{ ...harbor, permissions: ["customer.read"] }, bay]);
    begin({ rooftopId: harbor.rooftopId });
    await noToast();
  });

  it("stays, once for each visit however often it is sent, and lists two", async () => {
    await openArea(undefined, movingNow);
    begin();
    clock.at = liveToastRepeatMs * 2;
    await advance(liveToastRepeatMs * 2);
    begin();
    await advance(50);
    expect(await toastItems()).toHaveLength(1);
    begin({ visitId: secondVisit });
    expect(await toastItems()).toHaveLength(2);
  });

  it("goes when its visit ends, and only then", async () => {
    await openArea();
    begin();
    begin({ visitId: secondVisit });
    expect(await toastItems()).toHaveLength(2);
    end(crmId("f6", 3));
    await advance(50);
    expect(await toastItems()).toHaveLength(2);
    end(visitId.toUpperCase());
    expect(await toastItems()).toHaveLength(1);
    end(secondVisit);
    expect(toasts()).not.toBeInTheDocument();
  });

  it("goes when I leave the CRM area", async () => {
    const app = await openArea();
    begin();
    expect(await toastItems()).toHaveLength(1);
    await typist().click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: /^Chat/ }));
    await waitFor(() => {
      expect(app.location()).toBe("/chat");
    });
    expect(toasts()).not.toBeInTheDocument();
  });

  const openReads = (app: CrmAreaResult, rooftopId = store) => app.crm.showroomRequests.filter((r) => r.path === `/api/showroom/${rooftopId}/open-visits`).length;

  it("reads the lists at once with the toast, and its other copy reads nothing more", async () => {
    const app = renderCrmArea("/crm/showroom");
    await screen.findByRole("heading", { level: 1, name: "Showroom" });
    await waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    await appSettled();
    expect(openReads(app)).toBe(1);
    act(() => {
      fakeRealtime().emitCrm("assigned", "crm.showroom.visit_started", started());
    });
    await advance(1000);
    expect(openReads(app)).toBe(2);
    sendToEveryone("crm.showroom.visit_started", started());
    await advance(16_000);
    expect(openReads(app)).toBe(2);
  });

  describe("after a reconnect", () => {
    const [first, second] = [visitOf(1, { id: visitId }), visitOf(2, { id: secondVisit })];
    const reconnect = async () => {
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
      await advance(1000);
      await appSettled();
    };
    async function called(): Promise<CrmAreaResult> {
      const app = await openArea();
      app.crm.state.showroom.visits[store] = [first, second];
      begin();
      begin({ visitId: secondVisit });
      expect(await toastItems()).toHaveLength(2);
      return app;
    }

    it("goes when its visit ended meanwhile, and the other stays", async () => {
      const app = await called();
      app.crm.state.showroom.visits[store] = [second];
      expect(openReads(app)).toBe(0);
      await reconnect();
      expect(await toastItems()).toHaveLength(1);
      expect(openReads(app)).toBe(1);
      end(secondVisit);
      expect(toasts()).not.toBeInTheDocument();
    });

    it("stays when the list cannot be read", async () => {
      const app = await called();
      app.crm.state.showroom.visits[store] = [];
      app.crm.state.showroom.failing = [{ method: "GET", path: "/open-visits", status: 500, slug: "server-error", times: 9 }];
      await reconnect();
      await advance(10_000);
      expect(await toastItems()).toHaveLength(2);
    });

    it("stays when the list is cut off without it", async () => {
      const app = await called();
      app.crm.state.showroom.visits[store] = Array.from({ length: maxOpenVisits + 1 }, (_, i) => visitOf(100 + i));
      await reconnect();
      expect(openReads(app)).toBe(1);
      expect(await toastItems()).toHaveLength(2);
    });

    it("goes when the store is no longer mine", async () => {
      const app = await called();
      app.crm.state.showroom.failing = [{ method: "GET", path: "/open-visits", status: 404, slug: "not-found", times: 1 }];
      await reconnect();
      expect(toasts()).not.toBeInTheDocument();
    });

    it("reads nothing when nobody was called", async () => {
      const app = await openArea();
      await reconnect();
      expect(openReads(app)).toBe(0);
    });
  });

  it("does not call me to a visit whose end came first", async () => {
    await openArea();
    end(visitId);
    begin();
    await noToast();
  });

  it("a visit that ended is forgotten after a minute, one still open is not", async () => {
    await openArea(undefined, movingNow);
    begin();
    begin({ visitId: secondVisit });
    expect(await toastItems()).toHaveLength(2);
    end(visitId);
    clock.at = liveToastRepeatMs - 1;
    begin();
    await advance(50);
    expect(await toastItems()).toHaveLength(1);
    // Seen from outside only by a start that could not come so late: nothing is kept that would stop it.
    clock.at = liveToastRepeatMs;
    begin();
    begin({ visitId: secondVisit });
    expect(await toastItems()).toHaveLength(2);
  });

  it("closed by keyboard it stays closed, and focus goes back", async () => {
    await openArea();
    begin();
    const u = typist();
    const tasks = within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Tasks" });
    tasks.focus();
    const close = within(await screen.findByRole("region", { name: "Notifications" })).getByRole("button", { name: "Close" });
    for (let i = 0; i < 50 && document.activeElement !== close; i += 1) await u.tab();
    expect(close).toHaveFocus();
    await u.keyboard("{Enter}");
    expect(toasts()).not.toBeInTheDocument();
    expect(document.activeElement).not.toBe(document.body);
    begin();
    await noToast();
  });

  it("the link selects the visit's store and keeps the choice", async () => {
    const app = await openArea([bay, harbor]);
    expect(storeChoice()).toHaveDisplayValue("Bay Motors");
    begin({ rooftopId: harbor.rooftopId.toUpperCase() });
    await screen.findByRole("region", { name: "Notifications" });
    expect(storeChoice()).toHaveDisplayValue("Bay Motors");
    await typist().click(link());
    expect(await screen.findByRole("heading", { level: 1, name: "Showroom" })).toHaveFocus();
    expect(app.location()).toBe("/crm/showroom");
    expect(storeChoice()).toHaveDisplayValue("Harbor Motors");
    expect(keptStore()).toBe(harbor.rooftopId);
    expect(toasts()).not.toBeInTheDocument();
    await appSettled();
    expect(app.crm.showroomRequests.filter((r) => r.path.includes(bay.rooftopId))).toEqual([]);
  });

  it("on the Showroom page of another store the link shows the visit's store and focus goes to the heading", async () => {
    const app = renderCrmArea("/crm/showroom", { stores: [bay, harbor] });
    await screen.findByRole("heading", { level: 1, name: "Showroom" });
    await appSettled();
    begin({ rooftopId: harbor.rooftopId });
    const u = typist();
    (await screen.findByRole("button", { name: "Join the queue" })).focus();
    for (let i = 0; i < 50 && document.activeElement !== link(); i += 1) await u.tab();
    await u.keyboard("{Enter}");
    expect(storeChoice()).toHaveDisplayValue("Harbor Motors");
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1, name: "Showroom" })).toHaveFocus();
    });
    expect(app.location()).toBe("/crm/showroom");
  });

  it("at the store selected already the link only opens the page", async () => {
    await openArea([bay, harbor]);
    begin({ rooftopId: bay.rooftopId });
    await screen.findByRole("region", { name: "Notifications" });
    await typist().click(link());
    await screen.findByRole("heading", { level: 1, name: "Showroom" });
    expect(storeChoice()).toHaveDisplayValue("Bay Motors");
  });

  it.each([
    ["the store", [bay, exampleStore]],
    ["lead.read there", [bay, { ...harbor, permissions: ["customer.read"] }, exampleStore]],
  ])("goes when I lose %s, and the store I work in stays", async (_what, next) => {
    const app = await openArea([bay, harbor, exampleStore]);
    await typist().selectOptions(storeChoice(), exampleStore.name);
    begin({ rooftopId: harbor.rooftopId });
    begin({ visitId: secondVisit, rooftopId: bay.rooftopId });
    expect(await toastItems()).toHaveLength(2);
    app.setStores(next);
    readMe();
    await waitFor(async () => {
      expect(await toastItems()).toHaveLength(1);
    });
    expect(storeChoice()).toHaveDisplayValue(exampleStore.name);
  });

  it("goes when the person changes", async () => {
    const app = await openArea();
    begin();
    expect(await toastItems()).toHaveLength(1);
    app.account.state.userId = crmId("b0", 8);
    readMe();
    await waitFor(() => {
      expect(toasts()).not.toBeInTheDocument();
    });
  });

  it("no name from a showroom push reaches the toast, the console, the address or storage", async () => {
    const calls = (["log", "info", "warn", "error", "debug"] as const).map((name) => vi.spyOn(console, name));
    const app = await openArea();
    begin({ customerName: "Jordan Sample", phone: "+15550100123" });
    await screen.findByRole("region", { name: "Notifications" });
    await typist().click(link());
    await screen.findByRole("heading", { level: 1, name: "Showroom" });
    await appSettled();
    const kept = Array.from({ length: sessionStorage.length }, (_, index) => sessionStorage.getItem(sessionStorage.key(index) ?? "") ?? "");
    const said = calls.flatMap((spy) => spy.mock.calls.flat().map((arg) => String(arg)));
    expect([document.body.textContent, ...app.locations, JSON.stringify(app.states), ...kept, ...said].filter((text) => /Jordan|5550100123/.test(text))).toEqual([]);
    expect(calls.flatMap((spy) => spy.mock.calls)).toEqual([]);
  });
});
