import { createContext } from "react";
import type { Realtime } from "../api/realtime";

/** The query key root of every chat query: re-read whenever the realtime connection (re)connects, since a nudge may have been missed. */
export const chatQueryRoot = ["chat"] as const;

/** The current session's realtime instance, as an external store (it changes when the session does). */
export interface RealtimeSlot {
  get: () => Realtime | undefined;
  subscribe: (listener: () => void) => () => void;
}

/** The slot `RealtimeProvider` owns: what the hooks read, and the setter only the provider uses. */
export interface WritableRealtimeSlot extends RealtimeSlot {
  set: (next: Realtime | undefined) => void;
}

export function createRealtimeSlot(): WritableRealtimeSlot {
  const listeners = new Set<() => void>();
  let value: Realtime | undefined;
  return {
    get: () => value,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    set: (next) => {
      value = next;
      for (const listener of [...listeners]) listener();
    },
  };
}

export const RealtimeContext = createContext<RealtimeSlot | undefined>(undefined);
