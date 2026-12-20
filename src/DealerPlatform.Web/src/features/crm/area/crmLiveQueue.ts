import type { QueryKey } from "@tanstack/react-query";

/** Runs `run` after `ms` milliseconds; returns a function that cancels it. Tests pass one they run by hand. */
export type LiveSchedule = (ms: number, run: () => void) => () => void;

/** How long the queue waits after the last push before reading (pushes come in bursts: a lead is created and assigned at once). */
export const liveDebounceMs = 5000;
/** The longest a push waits to be read under a steady stream of pushes. */
export const liveMaxWaitMs = 15_000;
/** At most one read at once (for a push that raises a toast) in this time; the rest wait as usual. */
export const liveImmediateGapMs = 5000;

/** `active`: read again now if on screen, else only marked stale. `none`: only marked stale (nothing is read). */
export type RefetchType = "active" | "none";

export interface LiveQueue {
  /** Queues `keys` to be read again after the pause (5 seconds after the last push, 15 seconds after the first at most). */
  add: (keys: readonly QueryKey[]) => void;
  /**
   * Queues `keys` and reads everything queued at once, for a push that raises a toast, so the list shows what the toast says. At most
   * once per 5 seconds: a push inside that time waits as with `add`, so a burst cannot multiply the reads.
   */
  urgent: (keys: readonly QueryKey[]) => void;
  /** Stops: cancels the timers and marks what is still queued stale without reading it (the area is gone). */
  dispose: () => void;
}

const realSchedule: LiveSchedule = (ms, run) => {
  const handle = setTimeout(run, ms);
  return () => {
    clearTimeout(handle);
  };
};

/**
 * The CRM area's coalescing of pushes into reads (Task 7's rule: the store-wide waiting list behind My day is a heavy read). State: the
 * keys waiting (each once), a trailing timer restarted by every push, a deadline started by the first push of a batch, and the gap after
 * an immediate read. Either timer firing reads every waiting key (`invalidate` with `active`) and empties the queue.
 */
export function createLiveQueue(invalidate: (key: QueryKey, refetchType: RefetchType) => void, schedule: LiveSchedule = realSchedule): LiveQueue {
  const pending = new Map<string, QueryKey>();
  let cancelTrailing: (() => void) | undefined;
  let cancelDeadline: (() => void) | undefined;
  let cancelGap: (() => void) | undefined;
  let disposed = false;

  const put = (keys: readonly QueryKey[]) => {
    for (const key of keys) pending.set(JSON.stringify(key), key);
  };

  const flush = () => {
    cancelTrailing?.();
    cancelDeadline?.();
    cancelTrailing = undefined;
    cancelDeadline = undefined;
    const keys = [...pending.values()];
    pending.clear();
    for (const key of keys) invalidate(key, "active");
  };

  const add = (keys: readonly QueryKey[]) => {
    if (disposed || keys.length === 0) return;
    put(keys);
    cancelDeadline ??= schedule(liveMaxWaitMs, flush);
    cancelTrailing?.();
    cancelTrailing = schedule(liveDebounceMs, flush);
  };

  return {
    add,
    urgent: (keys) => {
      if (disposed) return;
      if (cancelGap !== undefined) {
        add(keys);
        return;
      }
      put(keys);
      flush();
      cancelGap = schedule(liveImmediateGapMs, () => {
        cancelGap = undefined;
      });
    },
    dispose: () => {
      if (disposed) return;
      disposed = true;
      for (const cancel of [cancelTrailing, cancelDeadline, cancelGap]) cancel?.();
      cancelTrailing = undefined;
      cancelDeadline = undefined;
      cancelGap = undefined;
      const keys = [...pending.values()];
      pending.clear();
      for (const key of keys) invalidate(key, "none");
    },
  };
}
