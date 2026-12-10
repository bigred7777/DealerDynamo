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
    const nextMidnight = new Date(today.getFullYear(), today.getMonth(), today.getDate() + 1, 0, 0, 1);
    const timer = setTimeout(refresh, Math.max(nextMidnight.getTime() - Date.now(), 1000));
    window.addEventListener("focus", refresh);
    document.addEventListener("visibilitychange", refresh);
    return () => {
      clearTimeout(timer);
      window.removeEventListener("focus", refresh);
      document.removeEventListener("visibilitychange", refresh);
    };
  }, [fixed, today]);
  return fixed ?? today;
}
