import { useQueryClient, type QueryKey } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { ApiError } from "../../../api/problem";
import type { CrmNudge } from "../../../api/realtime";
import { paths } from "../../../app/paths";
import { useCrmNudge, useRealtimeState } from "../../../app/useRealtime";
import { useToast, type ToastLink } from "../../../ui";
import { crmKeys } from "../crmKeys";
import { crmWords } from "../crmWords";
import { openVisitsRead } from "../showroom/showroomQueries";
import type { CrmAreaValue } from "./crmAreaContext";
import { createLiveQueue, type LiveQueue, type LiveSchedule } from "./crmLiveQueue";
import { useCrmArea } from "./useCrmArea";

/** The same toast (type and record) is shown at most once in this time, by the area's clock. */
export const liveToastRepeatMs = 60_000;
/**
 * After a personal push was read at once, its tenant-wide twin (same type and record) is dropped for this long: the server sends both,
 * with no order between them, and the twin's keys were just read.
 */
export const liveTwinDropMs = 5000;

const same = (a: string | undefined, b: string | undefined) => a !== undefined && b !== undefined && a.toLowerCase() === b.toLowerCase();

/**
 * A push's whole payload (type, store and every id, lower-cased), for telling the `notify` and `assigned` copies of ONE event apart from
 * other events: the two copies carry the same payload, while a reassignment of the same lead to someone else within seconds does not.
 */
function twinKey(nudge: CrmNudge): string {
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
  }
}

const callKey = (visitId: string) => `crm.showroom.visit_started:${visitId}`;

interface LiveToast {
  key: string;
  message: string;
  link: ToastLink;
  /** "You're up": the visit it calls to. It stays until that visit has ended. */
  visitId?: string;
}

/**
 * The toast a nudge raises, if any (design 5.4; showroom design 5.6): only a nudge addressed to this person, only for "a new lead assigned
 * to me", "a customer in the showroom is mine to take" (neither when they did it themselves, such as a lead entered by hand or a walk-in
 * they logged) and "a reply from one of my customers", and only when the person may open the page it links to. An event that names nobody
 * as its cause is not their own doing. Never a customer's name: the words are fixed.
 */
function toastFor(nudge: CrmNudge, area: CrmAreaValue): LiveToast | undefined {
  if (!nudge.personal) return undefined;
  if (nudge.type === "crm.showroom.visit_started" && nudge.visitId !== undefined) {
    if (!same(nudge.salespersonId, area.me.userId) || same(nudge.actorUserId, area.me.userId) || !area.can("lead.read", nudge.rooftopId)) return undefined;
    const visitId = nudge.visitId.toLowerCase();
    return {
      key: callKey(visitId),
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
 * - "You're up" stays until it is closed or followed, its visit ends, or the person can no longer see that store; it is raised once for
 *   each visit. Its link selects the visit's store, since the Showroom page shows the selected one;
 * - after a reconnect (not the first connect) every CRM query is read again through the same queue, since pushes may have been missed, and
 *   the open visits of each "You're up" are read at once, to close one whose visit has ended;
 * - leaving the area closes the area's toasts and marks what was still waiting stale.
 * Nothing about a push is logged or kept beyond memory.
 */
export function useCrmLive({ schedule }: UseCrmLiveOptions = {}): void {
  const area = useCrmArea();
  const queryClient = useQueryClient();
  const toast = useToast();
  // The queue lives as long as the area (an external thing, so kept in a ref): created on mount, disposed when the area goes.
  const queueRef = useRef<LiveQueue | undefined>(undefined);
  // When each toast was last raised (or its visit ended), by its key; dropped once it can stop nothing any more (`forgetOld`).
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

  // "You're up", by visit: its toast and its store. One the person closed stays listed until its visit ends, which does no harm.
  const calls = useRef(new Map<string, { toast: number; storeId: string }>());
  /** A toast may come again after a minute; one "You're up" may not while its visit is open. A start sent before the end comes well within it. */
  const forgetOld = (now: number) => {
    for (const [key, at] of shownAt.current) {
      const calling = [...calls.current.keys()].some((visitId) => callKey(visitId) === key);
      if (!calling && now - at >= liveToastRepeatMs) shownAt.current.delete(key);
    }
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

  useCrmNudge((nudge) => {
    const queue = queueRef.current;
    if (queue === undefined) return;
    if (!area.stores.some((store) => same(store.rooftopId, nudge.rooftopId))) return;
    const keys = liveKeysFor(nudge);
    if (keys === undefined) return;
    const now = area.now().getTime();
    forgetOld(now);
    if (nudge.type === "crm.showroom.visit_ended" && nudge.visitId !== undefined) {
      const visitId = nudge.visitId.toLowerCase();
      const call = calls.current.get(visitId);
      if (call !== undefined) toast.dismiss(call.toast);
      calls.current.delete(visitId);
      // Pushes can come out of order: its start, if it comes after this, calls nobody.
      shownAt.current.set(callKey(visitId), now);
    }
    if (!nudge.personal) {
      const read = readAt.current.get(twinKey(nudge));
      if (read !== undefined && now - read >= 0 && now - read < liveTwinDropMs) return;
    }
    const raised = toastFor(nudge, area);
    // A reply from a customer whose History is on screen is read at once and announced there: no toast says it again.
    if (raised !== undefined && nudge.type === "crm.message.received" && nudge.customerId !== undefined && area.openHistories.has(nudge.customerId)) {
      readAt.current.set(twinKey(nudge), now);
      queue.urgent(keys);
      return;
    }
    const last = raised === undefined ? undefined : shownAt.current.get(raised.key);
    // A visit starts once, so whatever comes again about its start is the same news.
    if (raised === undefined || (last !== undefined && (raised.visitId !== undefined || now - last < liveToastRepeatMs))) {
      queue.add(keys);
      return;
    }
    shownAt.current.set(raised.key, now);
    readAt.current.set(twinKey(nudge), now);
    queue.urgent(keys);
    if (raised.visitId === undefined) {
      ownToasts.current.add(toast.show(raised.message, { link: raised.link }));
      return;
    }
    const { rooftopId } = nudge;
    const follow = () => {
      goToStore(rooftopId);
    };
    const shown = toast.show(raised.message, { link: { ...raised.link, onFollow: follow }, stays: true });
    ownToasts.current.add(shown);
    calls.current.set(raised.visitId, { toast: shown, storeId: rooftopId });
  });

  // Read everything again after a reconnect: a push sent while the connection was down is never sent again.
  const state = useRealtimeState();
  const previous = useRef(state);
  useEffect(() => {
    const before = previous.current;
    previous.current = state;
    if (state !== "connected" || before !== "reconnecting") return;
    queueRef.current?.add([crmKeys.all]);
    // The end of a visit may have been missed too: "You're up" goes when its store's whole list lacks it, or the store is not mine any
    // more. A list that cannot be read, or is cut off, says nothing, so it stays.
    const called = new Map([...calls.current].map(([visitId, call]) => [visitId, call.storeId]));
    const over = (visitId: string) => {
      const call = calls.current.get(visitId);
      if (call !== undefined) toast.dismiss(call.toast);
      calls.current.delete(visitId);
    };
    for (const calledTo of new Set(called.values())) {
      const mine = [...called].filter(([, at]) => at === calledTo).map(([visitId]) => visitId);
      void queryClient.query({ ...openVisitsRead(calledTo), staleTime: 0 }).then(
        ({ visits, more }) => {
          if (!more) mine.filter((visitId) => !visits.some((v) => same(v.id, visitId))).forEach(over);
        },
        (error: unknown) => {
          if (error instanceof ApiError && error.status === 404) mine.forEach(over);
        },
      );
    }
  }, [state, queryClient, toast]);
}
