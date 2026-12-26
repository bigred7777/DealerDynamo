import { useQueryClient, type QueryClient, type QueryKey } from "@tanstack/react-query";
import { useCallback, useState } from "react";

/**
 * Reads what is kept under `queryKey` again and says whether an answer came, also when its page has gone meanwhile (another store was
 * chosen during a save: its answer is still told). Offline, TanStack Query holds a read back until the
 * connection returns and reports no failure (nor, once held, an end), so "read again" may be said only when this answers true. The held
 * read runs by itself on reconnection. With `limitMs`, a read that takes longer counts as not answered; it goes on.
 */
export async function readAgain(queryClient: QueryClient, queryKey: QueryKey, limitMs?: number): Promise<boolean> {
  const state = () => queryClient.getQueryState(queryKey);
  let stopWatching: () => void = () => undefined;
  const held = new Promise<false>((resolve) => {
    stopWatching = queryClient.getQueryCache().subscribe(() => {
      if (state()?.fetchStatus === "paused") resolve(false);
    });
  });
  const late = limitMs === undefined ? undefined : AbortSignal.timeout(limitMs);
  const over = new Promise<false>((resolve) => {
    late?.addEventListener("abort", () => {
      resolve(false);
    });
  });
  const read = queryClient.invalidateQueries({ queryKey, exact: true, refetchType: "all" }, { throwOnError: true }).then(
    () => state()?.isInvalidated === false,
    () => false,
  );
  try {
    return await Promise.race([read, held, over]);
  } finally {
    stopWatching();
  }
}

/** As `readAgain`, for every list under `prefix` that is on screen: true when there is one and each was answered. The others are marked stale. */
async function readShownAgain(queryClient: QueryClient, prefix: QueryKey): Promise<boolean> {
  const shown = queryClient.getQueryCache().findAll({ queryKey: prefix, type: "active" });
  void queryClient.invalidateQueries({ queryKey: prefix, refetchType: "none" });
  const answers = await Promise.all(shown.map((query) => readAgain(queryClient, query.queryKey)));
  return answers.length > 0 && answers.every(Boolean);
}

/**
 * For a screen that says what it read again after an unclear outcome: `record` and `lists` read and say whether an answer came, and only
 * then may the screen say so. `reading` meanwhile: the control that was pressed stays busy.
 */
export function useReadAgain() {
  const queryClient = useQueryClient();
  const [reading, setReading] = useState(false);
  const during = useCallback(async (read: Promise<boolean>) => {
    setReading(true);
    try {
      return await read;
    } finally {
      setReading(false);
    }
  }, []);
  const record = useCallback((queryKey: QueryKey) => during(readAgain(queryClient, queryKey)), [during, queryClient]);
  const lists = useCallback((prefix: QueryKey) => during(readShownAgain(queryClient, prefix)), [during, queryClient]);
  return { record, lists, reading };
}
