import { systemNow } from "../../app/clock";

/**
 * The time and the timers of a view as the dealer: the banner's minute tick and the stop when the time runs out. Injected (tests
 * pass a clock they move by hand); nothing here reads the real clock or the real timers directly.
 */
export interface ViewAsClock {
  now: () => Date;
  setTimeout: (run: () => void, ms: number) => number;
  clearTimeout: (handle: number) => void;
}

/** The real clock and the window's timers. */
export const systemClock: ViewAsClock = {
  now: systemNow,
  setTimeout: (run, ms) => window.setTimeout(run, ms),
  clearTimeout: (handle) => {
    window.clearTimeout(handle);
  },
};
