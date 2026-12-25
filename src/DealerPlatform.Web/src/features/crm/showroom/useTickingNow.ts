import { useEffect, useState } from "react";

/** How often what is on screen is brought up to date: a "35 minutes" is never more than this late. */
const tickMs = 30_000;

/**
 * The area's clock (`now`) as a value that moves on: read again every 30 seconds, and when the window or the tab comes back (timers can
 * sleep with the computer). One reading for the whole page, so its parts never disagree about the day at midnight.
 */
export function useTickingNow(now: () => Date): Date {
  const [at, setAt] = useState(() => now());
  useEffect(() => {
    const read = () => {
      setAt(now());
    };
    const timer = setInterval(read, tickMs);
    window.addEventListener("focus", read);
    document.addEventListener("visibilitychange", read);
    return () => {
      clearInterval(timer);
      window.removeEventListener("focus", read);
      document.removeEventListener("visibilitychange", read);
    };
  }, [now]);
  return at;
}
