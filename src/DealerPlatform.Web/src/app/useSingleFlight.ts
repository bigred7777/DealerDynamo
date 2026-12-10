import { useCallback, useRef } from "react";

/**
 * Runs one piece of async work at a time: `run(work)` while an earlier run is still going does nothing and resolves to false. For a
 * submit handler that must not send twice, beside the busy button: a form can be submitted again (Enter in a field) before the
 * busy state has rendered, and React Hook Form has a single `isSubmitting` flag that the second attempt resets.
 */
export function useSingleFlight(): (work: () => Promise<void>) => Promise<boolean> {
  const running = useRef(false);
  return useCallback(async (work: () => Promise<void>) => {
    if (running.current) return false;
    running.current = true;
    try {
      await work();
    } finally {
      running.current = false;
    }
    return true;
  }, []);
}
