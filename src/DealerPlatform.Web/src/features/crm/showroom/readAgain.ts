import type { QueryClient, QueryKey } from "@tanstack/react-query";

/**
 * Reads what is kept under `queryKey` again and says whether an answer came, also when its page has gone meanwhile (another store was
 * chosen during a save: its answer is still told). Offline, TanStack Query holds a read back until the
 * connection returns and reports no failure (nor, once held, an end), so "read again" may be said only when this answers true. The held
 * read runs by itself on reconnection.
 */
export async function readAgain(queryClient: QueryClient, queryKey: QueryKey): Promise<boolean> {
  const state = () => queryClient.getQueryState(queryKey);
  let stopWatching: () => void = () => undefined;
  const held = new Promise<false>((resolve) => {
    stopWatching = queryClient.getQueryCache().subscribe(() => {
      if (state()?.fetchStatus === "paused") resolve(false);
    });
  });
  const read = queryClient.invalidateQueries({ queryKey, exact: true, refetchType: "all" }, { throwOnError: true }).then(
    () => state()?.isInvalidated === false,
    () => false,
  );
  try {
    return await Promise.race([read, held]);
  } finally {
    stopWatching();
  }
}
