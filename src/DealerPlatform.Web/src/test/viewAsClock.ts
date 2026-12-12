import type { ViewAsClock } from "../features/viewas/clock";
import { fakeServerNow } from "./fixtures/tenants";

/** A clock and timers moved by hand: `advance(ms)` moves the time and runs every timer that falls due, in order. No real waits. */
export interface ManualClock extends ViewAsClock {
  advance: (ms: number) => void;
  /** Moves the time without running any timer, as when the computer sleeps or the tab is hidden. */
  jump: (ms: number) => void;
  /** The timers waiting, for tests that check nothing else is scheduled. */
  pending: () => number;
}

export function manualClock(start: Date = fakeServerNow): ManualClock {
  let now = start.getTime();
  let next = 1;
  const timers = new Map<number, { at: number; run: () => void }>();
  return {
    now: () => new Date(now),
    setTimeout: (run, ms) => {
      const id = next++;
      timers.set(id, { at: now + Math.max(ms, 0), run });
      return id;
    },
    clearTimeout: (id) => {
      timers.delete(id);
    },
    advance: (ms) => {
      const end = now + ms;
      for (;;) {
        const due = [...timers.entries()].filter(([, t]) => t.at <= end).sort((a, b) => a[1].at - b[1].at || a[0] - b[0])[0];
        if (due === undefined) break;
        timers.delete(due[0]);
        now = due[1].at;
        due[1].run();
      }
      now = end;
    },
    jump: (ms) => {
      now += ms;
    },
    pending: () => timers.size,
  };
}
