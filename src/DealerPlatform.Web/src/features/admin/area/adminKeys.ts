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

/** Whether two prefixes name the same area (mode, dealer and session). */
export function samePrefix(a: AdminPrefix, b: AdminPrefix): boolean {
  return hashOf(a) === hashOf(b);
}

/**
 * The area's bookkeeping, per query client: how many mounted providers use each prefix, and the removal counts. Per client rather
 * than per module so that each test's own client starts from nothing, whatever earlier tests did, and so that two clients (there
 * is one in the app) can never see each other's counts.
 */
interface AreaState {
  prefixRemovals: Map<string, number>;
  mounted: Map<string, number>;
}
const states = new WeakMap<QueryClient, AreaState>();

function stateOf(queryClient: QueryClient): AreaState {
  let state = states.get(queryClient);
  if (state === undefined) {
    state = { prefixRemovals: new Map(), mounted: new Map() };
    states.set(queryClient, state);
  }
  return state;
}

/**
 * The removal count of `prefix` in `queryClient`: it changes whenever that prefix's queries are removed. A read or write notes the
 * prefix and this count when it starts; its result (and its callbacks) count only while the area still shows that same prefix and
 * the count has not changed (see `isRunCurrent`).
 */
export function adminFence(queryClient: QueryClient, prefix: AdminPrefix): number {
  return stateOf(queryClient).prefixRemovals.get(hashOf(prefix)) ?? 0;
}

/** What a read or write notes when it starts: the area it belongs to and that area's removal count. */
export interface RunNote {
  prefix: AdminPrefix;
  fence: number;
}

export function noteRun(queryClient: QueryClient, prefix: AdminPrefix): RunNote {
  return { prefix, fence: adminFence(queryClient, prefix) };
}

/**
 * Whether a run noted as `note` still belongs to the area on screen: the area shows the same prefix now (`current`; a page kept
 * mounted while only the dealer or session changed shows another), that prefix's provider is mounted, and its data has not been
 * removed since.
 */
export function isRunCurrent(queryClient: QueryClient, note: RunNote, current: AdminPrefix): boolean {
  return samePrefix(note.prefix, current) && isAdminPrefixMounted(queryClient, note.prefix) && adminFence(queryClient, note.prefix) === note.fence;
}

function noteRemoved(state: AreaState, hash: string): void {
  state.prefixRemovals.set(hash, (state.prefixRemovals.get(hash) ?? 0) + 1);
}

const isAdminKey = (key: QueryKey) => key[0] === "admin";

/** Whether an `AdminAreaProvider` for `prefix` is mounted with `queryClient`. */
export function isAdminPrefixMounted(queryClient: QueryClient, prefix: AdminPrefix): boolean {
  return (stateOf(queryClient).mounted.get(hashOf(prefix)) ?? 0) > 0;
}

/** Thrown by `removeAdminQueries` in development and tests when an area provider is still mounted. */
export class AdminAreaStillMountedError extends Error {
  override readonly name = "AdminAreaStillMountedError";

  constructor() {
    super("removeAdminQueries was called while the area is still shown. Call it once the area's pages have gone.");
  }
}

/**
 * For tests: removes every area query (`["admin"]`) of areas that are no longer shown. Nothing in the app calls it: stopping a view
 * or navigating away unmounts the area's provider, whose release (`retainAdminPrefix`) removes that area's queries, and sign-out
 * clears the whole cache on arrival at sign-in. It keeps this module's per-QueryClient counters as the release does: in-flight reads
 * are cancelled (their answers are dropped) and late write callbacks are silenced. The queries of a provider that is still mounted
 * are never removed (its pages would hang or fetch again); in development and tests that misuse throws `AdminAreaStillMountedError`
 * so it is noticed, after removing the rest.
 */
export function removeAdminQueries(queryClient: QueryClient): void {
  const state = stateOf(queryClient);
  const cache = queryClient.getQueryCache();
  let skipped = false;
  for (const query of cache.findAll({ queryKey: ["admin"] })) {
    const hash = hashOf(query.queryKey);
    if ((state.mounted.get(hash) ?? 0) > 0) {
      skipped = true;
      continue;
    }
    noteRemoved(state, hash);
    cache.remove(query);
  }
  if (skipped && import.meta.env.DEV) {
    throw new AdminAreaStillMountedError();
  }
}

/**
 * For `AdminAreaProvider` only. Marks `prefix` as mounted and removes the area queries of every prefix that is not mounted (a
 * previous dealer, session or mode). Returns the release: once no provider for `prefix` is mounted any more (checked in a
 * microtask, so a remount in the same commit, as StrictMode does, keeps the data), its queries are removed too.
 */
export function retainAdminPrefix(queryClient: QueryClient, prefix: AdminPrefix): () => void {
  const state = stateOf(queryClient);
  const counts = state.mounted;
  const hash = hashOf(prefix);
  counts.set(hash, (counts.get(hash) ?? 0) + 1);
  const cache = queryClient.getQueryCache();
  for (const query of cache.findAll({ predicate: (q) => isAdminKey(q.queryKey) && (counts.get(hashOf(q.queryKey)) ?? 0) === 0 })) {
    noteRemoved(state, hashOf(query.queryKey));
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
      noteRemoved(state, hash);
      queryClient.removeQueries({ queryKey: [...prefix] });
    });
  };
}
