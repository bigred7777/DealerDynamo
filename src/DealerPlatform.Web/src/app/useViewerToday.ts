import { useEffect, useState } from "react";

const sameLocalDay = (a: Date, b: Date) =>
  a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate();

/**
 * The viewer's "today" (a Date on their local calendar day), kept current: it moves to the new day at local midnight, and when the
 * window regains focus or becomes visible again (timers can sleep with the computer). A page left open past midnight is then right.
 * `fixed` (tests) is returned as it is and never changes.
 */
export function useViewerToday(fixed?: Date): Date {
  const [today, setToday] = useState(() => fixed ?? new Date());
  useEffect(() => {
    if (fixed !== undefined) return;
    const refresh = () => {
      const now = new Date();
      setToday((previous) => (sameLocalDay(previous, now) ? previous : now));
    };
    // One timer at a time, for just after the next local midnight; when it fires early (clock changes, throttled timers) and it
    // is still the same day, the next one is scheduled from the new time.
    let timer: ReturnType<typeof setTimeout> | undefined;
    const schedule = () => {
      const now = new Date();
      const nextMidnight = new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1, 0, 0, 1);
      timer = setTimeout(() => {
        refresh();
        schedule();
      }, Math.max(nextMidnight.getTime() - now.getTime(), 1000));
    };
    schedule();
    window.addEventListener("focus", refresh);
    document.addEventListener("visibilitychange", refresh);
    return () => {
      clearTimeout(timer);
      window.removeEventListener("focus", refresh);
      document.removeEventListener("visibilitychange", refresh);
    };
  }, [fixed]);
  return fixed ?? today;
}
