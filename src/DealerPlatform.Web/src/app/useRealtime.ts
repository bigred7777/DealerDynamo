import { useCallback, useContext, useEffect, useEffectEvent, useSyncExternalStore } from "react";
import type { ChatNudges, ChatNudgeType, CrmNudge, Realtime, RealtimeState } from "../api/realtime";
import { RealtimeContext } from "./realtimeContext";

/** The current session's realtime connection, or undefined when nobody is signed in. Needs a `RealtimeProvider` above it. */
export function useRealtime(): Realtime | undefined {
  const slot = useContext(RealtimeContext);
  if (slot === undefined) {
    throw new Error("useRealtime() needs a RealtimeProvider above it.");
  }
  return useSyncExternalStore(slot.subscribe, slot.get);
}

const noSubscription = () => undefined;

/** The connection's state; "stopped" when there is no connection (signed out, or still checking who is signed in). */
export function useRealtimeState(): RealtimeState {
  const realtime = useRealtime();
  const subscribe = useCallback((listener: () => void) => realtime?.onState(listener) ?? noSubscription, [realtime]);
  return useSyncExternalStore(subscribe, () => realtime?.state() ?? "stopped");
}

/**
 * Calls `handler` with each nudge of `type`. The latest handler is always the one called, without subscribing again on each render;
 * a new session's connection is subscribed afresh.
 */
export function useRealtimeEvent<T extends ChatNudgeType>(type: T, handler: (payload: ChatNudges[T]) => void): void {
  const realtime = useRealtime();
  const onNudge = useEffectEvent(handler);
  useEffect(
    () =>
      realtime?.on(type, (payload) => {
        onNudge(payload);
      }),
    [realtime, type],
  );
}

/**
 * Calls `handler` with each CRM nudge (`notify` and `assigned` from the dealership hub, ids only). As `useRealtimeEvent`: the latest
 * handler is called, and a new session's connection is subscribed afresh. Staff connections never deliver one.
 */
export function useCrmNudge(handler: (nudge: CrmNudge) => void): void {
  const realtime = useRealtime();
  const onNudge = useEffectEvent(handler);
  useEffect(
    () =>
      realtime?.onCrm((nudge) => {
        onNudge(nudge);
      }),
    [realtime],
  );
}
