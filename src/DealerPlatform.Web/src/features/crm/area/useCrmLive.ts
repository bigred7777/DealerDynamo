import { CancelledError, useQueryClient, type QueryKey } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { ApiError } from "../../../api/problem";
import { currentSessionGeneration } from "../../../api/queryClient";
import type { CrmNudge } from "../../../api/realtime";
import { paths } from "../../../app/paths";
import { useCrmNudge, useRealtimeState } from "../../../app/useRealtime";
import { useToast, type ToastLink } from "../../../ui";
import { crmKeys } from "../crmKeys";
import type { OpenVisits, UpQueueEntry } from "../crmTypes";
import { mayBeAccessChange } from "../crmProblems";
import { crmWords } from "../crmWords";
import { readAgain } from "../readAgain";
import { openVisitsRead } from "../showroom/showroomQueries";
import type { CrmAreaValue } from "./crmAreaContext";
import { createLiveQueue, type LiveQueue, type LiveSchedule } from "./crmLiveQueue";
import { useCrmArea } from "./useCrmArea";

/** The same toast (type and record) is shown at most once in this time, by the area's clock. */
export const liveToastRepeatMs = 60_000;
/**
 * A call for a visit's salesperson, or a handover, that comes again within this time is the same one, delivered twice: a push has no number
 * of its own. Real calls about a visit are at least a minute apart.
 */
export const liveRepeatMs = 30_000;
/**
 * After a personal push was read at once, its tenant-wide twin (same type and record) is dropped for this long: the server sends both,
 * with no order between them, and the twin's keys were just read.
 */
export const liveTwinDropMs = 5000;

const same = (a: string | undefined, b: string | undefined) => a !== undefined && b !== undefined && a.toLowerCase() === b.toLowerCase();

/**
 * A push's whole payload (type, store and every id, lower-cased), for telling the `notify` and `assigned` copies of ONE event apart from
 * other events: the two copies carry the same payload, while a reassignment of the same lead to someone else within seconds does not. The
 * copy for a visit's earlier salesperson carries less: a handover is told by its visit and whose it is now.
 */
function twinKey(nudge: CrmNudge): string {
  if (nudge.type === "crm.showroom.visit_handed_over") return [nudge.type, nudge.rooftopId, nudge.visitId, nudge.toUserId].join(":").toLowerCase();
  // eslint-disable-next-line @typescript-eslint/no-unused-vars
  const { personal, ...payload } = nudge;
  return JSON.stringify(
    Object.entries(payload)
      .map(([name, value]) => [name, typeof value === "string" ? value.toLowerCase() : value] as const)
      .sort(([a], [b]) => a.localeCompare(b)),
  );
}

/**
 * The queries a CRM nudge makes stale (design 5.4: a push only says which lists to read again), or undefined when it lacks the id its
 * type needs (dropped). Keys are scoped to the push's store where the key has one; prefixes otherwise.
 */
export function liveKeysFor(nudge: CrmNudge): QueryKey[] | undefined {
  const store = nudge.rooftopId;
  const { leadId, customerId, opportunityId, appointmentId, visitId } = nudge;
  switch (nudge.type) {
    case "crm.lead.created":
    case "crm.lead.unassigned":
      return leadId === undefined ? undefined : [crmKeys.myDay(store), crmKeys.leadLists(store), crmKeys.lead(leadId)];
    case "crm.lead.assigned":
      // The lead's open opportunity and open tasks follow a reassignment: the customer's record, the task lists and the opportunity
      // (its version moves; the push does not say which one, so every opportunity read on screen: final review B Minor 1) change too.
      return leadId === undefined
        ? undefined
        : [
            crmKeys.myDay(store),
            crmKeys.leadLists(store),
            crmKeys.lead(leadId),
            crmKeys.taskLists(),
            crmKeys.opportunityRecords(),
            ...(customerId === undefined ? [] : [crmKeys.customer(customerId)]),
          ];
    case "crm.lead.sla_breached":
      // My day's lists do not change when a first response is late.
      return leadId === undefined ? undefined : [crmKeys.leadLists(store), crmKeys.lead(leadId)];
    case "crm.opportunity.status_changed":
      // No lead id in this event: every lead record (only those on screen are read).
      return customerId === undefined || opportunityId === undefined
        ? undefined
        : [crmKeys.customer(customerId), crmKeys.opportunity(opportunityId), crmKeys.leadRecords()];
    case "crm.message.received":
      return customerId === undefined ? undefined : [crmKeys.myDay(store), crmKeys.timeline(customerId)];
    case "crm.appointment.scheduled":
    case "crm.appointment.changed":
      return appointmentId === undefined ? undefined : [crmKeys.appointmentLists(), crmKeys.myDay(store)];
    case "crm.upqueue.changed":
      return [crmKeys.upQueue(store)];
    case "crm.showroom.visit_started":
    case "crm.showroom.visit_ended":
      // Every day's list: a visit left open overnight ends on an earlier day's.
      return visitId === undefined ? undefined : [crmKeys.upQueue(store), crmKeys.openVisits(store), crmKeys.showroomBoards(store)];
    case "crm.showroom.visit_called":
      // Nothing on a screen changed.
      return visitId === undefined ? undefined : [];
    case "crm.showroom.visit_handed_over":
      // The opportunity can follow the visit, and the push does not say which one it is.
      return visitId === undefined || nudge.toUserId === undefined
        ? undefined
        : [crmKeys.upQueue(store), crmKeys.openVisits(store), crmKeys.showroomBoards(store), crmKeys.opportunityRecords()];
  }
}

const visitKey = (type: CrmNudge["type"], visitId: string) => `${type}:${visitId.toLowerCase()}`;
const handedAwayKey = (visitId: string) => `handedAway:${visitId}`;
/** Whether something last done `at` counts as just done. Not when the clock was set back since: then nobody knows how long ago it was. */
const within = (at: number | undefined, now: number, ms: number) => at !== undefined && now - at >= 0 && now - at < ms;
/** What calls a person to a visit, and who that is. */
const calledTo = (nudge: CrmNudge) => (nudge.type === "crm.showroom.visit_handed_over" ? nudge.toUserId : nudge.salespersonId);

interface LiveToast {
  key: string;
  message: string;
  link: ToastLink;
  /** "You're up": the visit it calls to. It stays until that visit has ended or is somebody else's. */
  visitId?: string;
}

/**
 * The toast a nudge raises, if any (design 5.4; showroom design 5.6): only a nudge addressed to this person, only for "a new lead assigned
 * to me", "a customer in the showroom is mine to take" (a visit began, was handed to me, or I am asked to come back to it; none of these
 * when they did it themselves, such as a lead entered by hand or a walk-in they logged) and "a reply from one of my customers", and only when the person may open the page it links to. An event that names nobody
 * as its cause is not their own doing. Never a customer's name: the words are fixed.
 */
function toastFor(nudge: CrmNudge, area: CrmAreaValue): LiveToast | undefined {
  if (!nudge.personal) return undefined;
  const calls = nudge.type === "crm.showroom.visit_started" || nudge.type === "crm.showroom.visit_called" || nudge.type === "crm.showroom.visit_handed_over";
  if (calls && nudge.visitId !== undefined) {
    if (!same(calledTo(nudge), area.me.userId) || same(nudge.actorUserId, area.me.userId) || !area.can("lead.read", nudge.rooftopId)) return undefined;
    const visitId = nudge.visitId.toLowerCase();
    return {
      key: visitKey(nudge.type, visitId),
      message: crmWords.live.youAreUp,
      link: { label: crmWords.live.openShowroom, to: paths.crm.showroom },
      visitId,
    };
  }
  if (nudge.type === "crm.lead.assigned" && nudge.leadId !== undefined) {
    if (same(nudge.actorUserId, area.me.userId) || !area.can("lead.read", nudge.rooftopId)) return undefined;
    return {
      key: `${nudge.type}:${nudge.leadId.toLowerCase()}`,
      message: crmWords.live.leadAssigned,
      link: { label: crmWords.live.openLead, to: paths.crm.lead(nudge.leadId) },
    };
  }
  if (nudge.type === "crm.message.received" && nudge.customerId !== undefined) {
    if (!area.canAnywhere("customer.read")) return undefined;
    return {
      key: `${nudge.type}:${nudge.customerId.toLowerCase()}`,
      message: crmWords.live.customerReplied,
      link: { label: crmWords.live.openCustomer, to: paths.crm.customer(nudge.customerId) },
    };
  }
  return undefined;
}

export interface UseCrmLiveOptions {
  /** The timers of the coalescing queue (tests pass one they run by hand). Default: the browser's. */
  schedule?: LiveSchedule | undefined;
}

/**
 * The CRM area's live updates (design 5.4), mounted by the area's shell, so nothing of it runs outside `/crm`:
 * - a push for a store that is not one of the person's CRM stores, or one that is malformed, is dropped: nothing is read, no toast;
 * - every other push marks its queries stale through one coalescing queue (`crmLiveQueue`), read only if they are on screen;
 * - "New lead assigned to you", "A customer replied" and "You're up" raise a toast with a link (and read at once, at most once per 5
 *   seconds); the tenant-wide copy of such a push, arriving after it, is dropped for 5 seconds (its keys were just read);
 * - "You're up" stays until it is closed or followed, its visit ends or is handed to somebody else, or the person can no longer see that
 *   store. There is one for each visit. A visit's start raises it once; being asked to come back, or handed the visit, raises it again. Its
 *   link selects the visit's store, since the Showroom page shows the selected one;
 * - whose visit was handed to somebody else is told so in an ordinary toast. The push has no names: they are read from the open visits;
 * - "You're up" for a handover is checked against the open visits, because the push can come late, after the visit was handed on;
 * - after a reconnect (not the first connect) every CRM query is read again through the same queue, since pushes may have been missed, and
 *   the open visits of each "You're up" are read at once, to close one whose visit has ended or is somebody else's;
 * - leaving the area closes the area's toasts and marks what was still waiting stale.
 * Nothing about a push is logged or kept beyond memory.
 */
export function useCrmLive({ schedule }: UseCrmLiveOptions = {}): void {
  const area = useCrmArea();
  const queryClient = useQueryClient();
  const toast = useToast();
  // The queue lives as long as the area (an external thing, so kept in a ref): created on mount, disposed when the area goes.
  const queueRef = useRef<LiveQueue | undefined>(undefined);
  // When each toast was last raised, by its key; dropped once it can stop nothing any more (`forgetOld`).
  const shownAt = useRef(new Map<string, number>());
  // Personal pushes read at once, by `twinKey`, with when: their tenant-wide twin arriving after them is not read again.
  const readAt = useRef(new Map<string, number>());

  useEffect(() => {
    const created = createLiveQueue((queryKey, refetchType) => {
      void queryClient.invalidateQueries({ queryKey, refetchType });
    }, schedule);
    queueRef.current = created;
    return () => {
      if (queueRef.current === created) queueRef.current = undefined;
      created.dispose();
    };
  }, [queryClient, schedule]);

  // The area's own toasts close when the area goes: toasts are a CRM thing only.
  const ownToasts = useRef(new Set<number>());
  useEffect(() => {
    const own = ownToasts.current;
    return () => {
      for (const id of own) toast.dismiss(id);
      own.clear();
    };
  }, [toast]);

  // "You're up", by visit: its toast and its store. One the person closed stays listed while the visit is theirs: its start raises no other.
  const calls = useRef(new Map<string, { toast: number; storeId: string }>());
  // Visits that ended, or were handed to somebody else, by id: pushes can come out of order, and one sent before that calls nobody.
  const over = useRef(new Map<string, { at: number; ended: boolean }>());
  /** What was sent before comes well within a minute. */
  const forgetOld = (now: number) => {
    for (const [key, at] of shownAt.current) if (now - at >= liveToastRepeatMs) shownAt.current.delete(key);
    for (const [visitId, { at }] of over.current) if (now - at >= liveToastRepeatMs) over.current.delete(visitId);
  };
  /** The visit is not this person's any more: its "You're up" goes. */
  const callIsOver = (visitId: string, now: number, ended: boolean) => {
    const call = calls.current.get(visitId);
    if (call !== undefined) toast.dismiss(call.toast);
    calls.current.delete(visitId);
    for (const type of ["crm.showroom.visit_called", "crm.showroom.visit_handed_over"] as const) shownAt.current.delete(visitKey(type, visitId));
    over.current.set(visitId, { at: now, ended: ended || over.current.get(visitId)?.ended === true });
  };
  const latest = useRef(area);
  useEffect(() => {
    latest.current = area;
    for (const [visitId, call] of calls.current) {
      if (area.can("lead.read", call.storeId)) continue;
      toast.dismiss(call.toast);
      calls.current.delete(visitId);
    }
  }, [area, toast]);

  /** Selects the store of a visit, as the selector does, if it is (still) one the person sees the showroom of. */
  const goToStore = (wanted: string) => {
    const now = latest.current;
    if (same(now.store.rooftopId, wanted) || !now.can("lead.read", wanted)) return;
    now.setStore(wanted);
  };

  /**
   * Tells the person that their visit was handed to somebody else, by name as far as the names can be had: from the store's open visits,
   * read now, or from what the page had when they cannot be read. Nothing when the visit is theirs again, or the store is not any more.
   */
  const sayHandedAway = async (storeId: string, visitId: string, toUserId: string) => {
    const queue = queueRef.current;
    const session = currentSessionGeneration();
    const listed = (visits: OpenVisits["visits"] | undefined) => visits?.find((v) => same(v.id, visitId));
    const before = listed(queryClient.getQueryData<OpenVisits>(crmKeys.openVisits(storeId))?.visits);
    const inQueue = queryClient.getQueryData<UpQueueEntry[]>(crmKeys.upQueue(storeId))?.find((m) => same(m.userId, toUserId));
    let read: OpenVisits | undefined;
    try {
      read = await queryClient.query({ ...openVisitsRead(storeId), staleTime: 0 });
    } catch (error) {
      if (mayBeAccessChange(error)) return;
    }
    // The area, the person or the store may have gone meanwhile.
    const area = latest.current;
    if (queue === undefined || queueRef.current !== queue || session !== currentSessionGeneration() || !area.can("lead.read", storeId)) return;
    const visit = listed(read?.visits);
    if (same(visit?.salespersonId ?? undefined, area.me.userId)) return;
    const customer = (visit ?? before)?.customerName?.trim();
    const theirs = same(visit?.salespersonId ?? undefined, toUserId) ? visit?.salespersonName?.trim() : undefined;
    const name = read === undefined ? inQueue?.displayName : theirs;
    const storeName = area.stores.length > 1 ? area.stores.find((s) => same(s.rooftopId, storeId))?.name : undefined;
    ownToasts.current.add(toast.show(crmWords.live.handedAway(customer === "" ? undefined : customer, name === "" ? undefined : name, storeName)));
  };

  /** Whether the open visits say that the visit is not this person's: with somebody else, or ended. A list that is cut off may just lack it. */
  const isOthers = ({ visits, more }: OpenVisits, visitId: string) => {
    const visit = visits.find((v) => same(v.id, visitId));
    return visit === undefined ? !more : !same(visit.salespersonId ?? undefined, latest.current.me.userId);
  };

  /**
   * A handover can be told late, or again, after the visit was handed on: closes the "You're up" (`shown`) it raised once the open visits,
   * read now, say so. A read that was under way already may be from before the handover, so only a second one is believed.
   */
  const closeUnlessMine = async (storeId: string, visitId: string, shown: number) => {
    const read = openVisitsRead(storeId);
    try {
      if (!isOthers(await queryClient.query({ ...read, staleTime: 0 }), visitId)) return;
    } catch (error) {
      if (!(error instanceof CancelledError)) return;
    }
    if (calls.current.get(visitId)?.toast !== shown || !(await readAgain(queryClient, read.queryKey))) return;
    const list = queryClient.getQueryData<OpenVisits>(crmKeys.openVisits(storeId));
    // Something newer may have replaced it, or closed it, meanwhile.
    if (list === undefined || !isOthers(list, visitId) || calls.current.get(visitId)?.toast !== shown) return;
    toast.dismiss(shown);
    calls.current.delete(visitId);
  };

  useCrmNudge((nudge) => {
    const queue = queueRef.current;
    if (queue === undefined) return;
    if (!area.stores.some((store) => same(store.rooftopId, nudge.rooftopId))) return;
    const keys = liveKeysFor(nudge);
    if (keys === undefined) return;
    const now = area.now().getTime();
    forgetOld(now);
    const visitId = nudge.visitId?.toLowerCase();
    if (nudge.type === "crm.showroom.visit_ended" && visitId !== undefined) callIsOver(visitId, now, true);
    if (nudge.type === "crm.showroom.visit_handed_over" && visitId !== undefined) {
      // Whoever has it now has not been told by anybody, even if they had it before.
      queryClient.removeQueries({ queryKey: crmKeys.visitCalls(visitId) });
      if (!same(nudge.toUserId, area.me.userId)) callIsOver(visitId, now, false);
      else {
        shownAt.current.delete(handedAwayKey(visitId));
        if (over.current.get(visitId)?.ended === false) over.current.delete(visitId);
      }
    }
    if (!nudge.personal) {
      if (within(readAt.current.get(twinKey(nudge)), now, liveTwinDropMs)) return;
    }
    if (nudge.handedAway === true) {
      const { rooftopId, toUserId } = nudge;
      readAt.current.set(twinKey(nudge), now);
      queue.urgent(keys);
      if (visitId === undefined || toUserId === undefined || !area.can("lead.read", rooftopId)) return;
      if (within(shownAt.current.get(handedAwayKey(visitId)), now, liveRepeatMs)) return;
      shownAt.current.set(handedAwayKey(visitId), now);
      void sayHandedAway(rooftopId, visitId, toUserId);
      return;
    }
    const raised = toastFor(nudge, area);
    // A reply from a customer whose History is on screen is read at once and announced there: no toast says it again.
    if (raised !== undefined && nudge.type === "crm.message.received" && nudge.customerId !== undefined && area.openHistories.has(nudge.customerId)) {
      readAt.current.set(twinKey(nudge), now);
      queue.urgent(keys);
      return;
    }
    const repeatMs = raised?.visitId === undefined || nudge.type === "crm.showroom.visit_started" ? liveToastRepeatMs : liveRepeatMs;
    if (raised !== undefined && raised.visitId === undefined) {
      // The clock was set back since: a lead or a reply counts as shown just now, or it would be said again. A call comes through instead.
      const last = shownAt.current.get(raised.key);
      if (last !== undefined && last > now) shownAt.current.set(raised.key, now);
    }
    const repeated = raised !== undefined && within(shownAt.current.get(raised.key), now, repeatMs);
    // A visit starts once, so whatever comes again about its start is the same news.
    const known = raised?.visitId !== undefined && (over.current.has(raised.visitId) || (nudge.type === "crm.showroom.visit_started" && calls.current.has(raised.visitId)));
    if (raised === undefined || repeated || known) {
      queue.add(keys);
      return;
    }
    shownAt.current.set(raised.key, now);
    readAt.current.set(twinKey(nudge), now);
    // An empty batch would only use up the one read at once that is allowed in five seconds.
    if (keys.length > 0) queue.urgent(keys);
    if (raised.visitId === undefined) {
      ownToasts.current.add(toast.show(raised.message, { link: raised.link }));
      return;
    }
    const { rooftopId } = nudge;
    const follow = () => {
      goToStore(rooftopId);
    };
    // One for each visit, announced anew.
    const showing = calls.current.get(raised.visitId);
    if (showing !== undefined) toast.dismiss(showing.toast);
    const shown = toast.show(raised.message, { link: { ...raised.link, onFollow: follow }, stays: true });
    ownToasts.current.add(shown);
    calls.current.set(raised.visitId, { toast: shown, storeId: rooftopId });
    if (nudge.type === "crm.showroom.visit_handed_over") void closeUnlessMine(rooftopId, raised.visitId, shown);
  });

  // Read everything again after a reconnect: a push sent while the connection was down is never sent again.
  const state = useRealtimeState();
  const previous = useRef(state);
  useEffect(() => {
    const before = previous.current;
    previous.current = state;
    if (state !== "connected" || before !== "reconnecting") return;
    queueRef.current?.add([crmKeys.all]);
    // The end of a visit, or its handover, may have been missed too: "You're up" goes when its store's list has it with somebody else, when
    // the whole list lacks it, or when the store is not mine any more. A list that cannot be read, or is cut off, says nothing, so it stays.
    const called = new Map([...calls.current].map(([visitId, call]) => [visitId, call.storeId]));
    const gone = (visitId: string) => {
      const call = calls.current.get(visitId);
      if (call !== undefined) toast.dismiss(call.toast);
      calls.current.delete(visitId);
    };
    for (const storeId of new Set(called.values())) {
      const mine = [...called].filter(([, at]) => at === storeId).map(([visitId]) => visitId);
      void queryClient.query({ ...openVisitsRead(storeId), staleTime: 0 }).then(
        (list) => {
          mine.filter((visitId) => isOthers(list, visitId)).forEach(gone);
        },
        (error: unknown) => {
          if (error instanceof ApiError && error.status === 404) mine.forEach(gone);
        },
      );
    }
  }, [state, queryClient, toast]);
}
