import { useEffect, useState } from "react";
import type { ViewAsClock } from "./clock";

/**
 * The time left in a session (milliseconds, the server's end against the injected clock plus the server clock's offset), kept current:
 * the component renders again each time a whole minute is passed, and at the end. One timer at a time, from the injected clock (no
 * request). Timers sleep with the computer or in a hidden tab, so it is worked out again on focus and when the tab is shown.
 */
export function useTimeLeft(expiresAt: number, offsetMs: number, clock: ViewAsClock): number {
  const [, setTick] = useState(0);
  useEffect(() => {
    let handle: number | undefined;
    const schedule = () => {
      const left = expiresAt - (clock.now().getTime() + offsetMs);
      if (left <= 0) return;
      const delay = left % 60_000 === 0 ? 60_000 : left % 60_000;
      handle = clock.setTimeout(() => {
        handle = undefined;
        setTick((tick) => tick + 1);
        schedule();
      }, delay);
    };
    const refresh = () => {
      if (handle !== undefined) clock.clearTimeout(handle);
      handle = undefined;
      setTick((tick) => tick + 1);
      schedule();
    };
    schedule();
    window.addEventListener("focus", refresh);
    document.addEventListener("visibilitychange", refresh);
    return () => {
      if (handle !== undefined) clock.clearTimeout(handle);
      window.removeEventListener("focus", refresh);
      document.removeEventListener("visibilitychange", refresh);
    };
  }, [expiresAt, offsetMs, clock]);
  return expiresAt - (clock.now().getTime() + offsetMs);
}
