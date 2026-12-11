import type { QueryClient, QueryKey } from "@tanstack/react-query";
import type { AdminAreaContextValue } from "./AdminAreaContext";

type PrefixSource = Pick<AdminAreaContextValue, "mode" | "tenantId" | "sessionId">;

/** The start of every area query key: `["admin", mode, tenantId, sessionId ?? "self"]`. */
export type AdminPrefix = readonly ["admin", AdminAreaContextValue["mode"], string, string];

export function adminPrefix({ mode, tenantId, sessionId }: PrefixSource): AdminPrefix {
  return ["admin", mode, tenantId, sessionId ?? "self"];
}

/** A query key in the area: the area's prefix, then `parts` (useAdminQuery uses the path and its parameters). */
export function adminKey(area: PrefixSource, ...parts: readonly unknown[]): QueryKey {
  return [...adminPrefix(area), ...parts];
}

/** An area request or result refused because its part of the area was left (or its data removed) while it was on its way. */
export class AdminAreaLeftError extends Error {
  override readonly name = "AdminAreaLeftError";

  constructor() {
    super("The page was left before the answer arrived.");
  }
}

/** Whether `error` is a late result of an area that was left: show nothing for it, as for `isSessionEnded`. */
export function isAdminAreaLeft(error: unknown): error is AdminAreaLeftError {
  return error instanceof AdminAreaLeftError;
}

const hashOf = (prefix: readonly unknown[]) => JSON.stringify(prefix.slice(0, 4));

/** Raised by `removeAdminQueries` (everything), and per prefix each time that prefix's queries are removed. */
let allRemovals = 0;
const prefixRemovals = new Map<string, number>();

/**
 * The removal count of `prefix`: it changes whenever that prefix's queries are removed. A read or write notes it when it starts and
 * drops its result (and its callbacks) when it has changed by the time the answer arrives.
 */
export function adminFence(prefix: AdminPrefix): number {
  return allRemovals + (prefixRemovals.get(hashOf(prefix)) ?? 0);
}

function noteRemoved(hash: string): void {
  prefixRemovals.set(hash, (prefixRemovals.get(hash) ?? 0) + 1);
}

const isAdminKey = (key: QueryKey) => key[0] === "admin";

/** Per query client: how many mounted `AdminAreaProvider`s use each prefix. */
const mounted = new WeakMap<QueryClient, Map<string, number>>();

function mountedIn(queryClient: QueryClient): Map<string, number> {
  let counts = mounted.get(queryClient);
  if (counts === undefined) {
    counts = new Map();
    mounted.set(queryClient, counts);
  }
  return counts;
}

/** Whether an `AdminAreaProvider` for `prefix` is mounted with `queryClient`. */
export function isAdminPrefixMounted(queryClient: QueryClient, prefix: AdminPrefix): boolean {
  return (mountedIn(queryClient).get(hashOf(prefix)) ?? 0) > 0;
}

/**
 * Removes every area query (`["admin"]`), whoever's: for code outside the area once the area's tree has gone (stopping a view,
 * after navigating away). Sign-out needs no call: the whole cache is cleared on arrival at sign-in. In-flight reads are cancelled
 * (their answers are dropped) and late write callbacks of any area are silenced.
 */
export function removeAdminQueries(queryClient: QueryClient): void {
  allRemovals += 1;
  queryClient.removeQueries({ queryKey: ["admin"] });
}

/**
 * For `AdminAreaProvider` only. Marks `prefix` as mounted and removes the area queries of every prefix that is not mounted (a
 * previous dealer, session or mode). Returns the release: once no provider for `prefix` is mounted any more (checked in a
 * microtask, so a remount in the same commit, as StrictMode does, keeps the data), its queries are removed too.
 */
export function retainAdminPrefix(queryClient: QueryClient, prefix: AdminPrefix): () => void {
  const counts = mountedIn(queryClient);
  const hash = hashOf(prefix);
  counts.set(hash, (counts.get(hash) ?? 0) + 1);
  const cache = queryClient.getQueryCache();
  for (const query of cache.findAll({ predicate: (q) => isAdminKey(q.queryKey) && (counts.get(hashOf(q.queryKey)) ?? 0) === 0 })) {
    noteRemoved(hashOf(query.queryKey));
    cache.remove(query);
  }
  let released = false;
  return () => {
    if (released) return;
    released = true;
    counts.set(hash, (counts.get(hash) ?? 1) - 1);
    queueMicrotask(() => {
      if ((counts.get(hash) ?? 0) > 0) return;
      counts.delete(hash);
      noteRemoved(hash);
      queryClient.removeQueries({ queryKey: [...prefix] });
    });
  };
}
