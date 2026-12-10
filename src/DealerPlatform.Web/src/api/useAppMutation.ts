// The one place that may import useMutation (see the no-restricted-imports rule in eslint.config.js).
// eslint-disable-next-line no-restricted-imports
import { useMutation, type DefaultError, type MutateOptions, type UseMutationOptions, type UseMutationResult } from "@tanstack/react-query";
import { useCallback } from "react";
import { currentSessionGeneration, SessionEndedError } from "./queryClient";

/** `options` with each callback replaced by one that does nothing once the session that `started` belongs to has ended. */
function guardCallbacks<TData, TError, TVariables, TOnMutateResult>(
  options: MutateOptions<TData, TError, TVariables, TOnMutateResult> | undefined,
  started: number,
): MutateOptions<TData, TError, TVariables, TOnMutateResult> | undefined {
  if (options === undefined) return undefined;
  const live = () => started === currentSessionGeneration();
  const { onSuccess, onError, onSettled } = options;
  const guarded: MutateOptions<TData, TError, TVariables, TOnMutateResult> = {};
  if (onSuccess !== undefined) {
    guarded.onSuccess = (...args) => {
      if (live()) onSuccess(...args);
    };
  }
  if (onError !== undefined) {
    guarded.onError = (...args) => {
      if (live()) onError(...args);
    };
  }
  if (onSettled !== undefined) {
    guarded.onSettled = (...args) => {
      if (live()) onSettled(...args);
    };
  }
  return guarded;
}

/** `mutate`'s arguments (variables, then per-call options) with the per-call callbacks guarded for the session `started`. */
function guardArguments<Rest extends unknown[]>(rest: Rest, started: number): Rest {
  // The callbacks are only passed through, so their exact types do not matter here.
  const [variables, callOptions] = rest as unknown as [unknown, MutateOptions<unknown, unknown, unknown> | undefined];
  const guarded = guardCallbacks(callOptions, started);
  return (guarded === undefined ? [variables] : [variables, guarded]) as unknown as Rest;
}

/**
 * `useMutation` for every screen: the same options and result, with late results kept away from the screen.
 *
 * A mutation that is still waiting when the session ends (sign-out or expiry) and answers afterwards, with success or failure, is
 * a late result. For a late result:
 * - none of the hook's `onSuccess`, `onError` or `onSettled` runs (the query client removes them; see `createQueryClient`);
 * - none of the per-call callbacks given to `mutate(variables, { onSuccess, onError, onSettled })` runs (guarded here);
 * - `mutateAsync` rejects with `SessionEndedError`, whatever the answer was. A `mutateAsync` caller should show nothing for it:
 *   `catch (error) { if (isSessionEnded(error)) return; ... }`. This is the only place a screen needs `isSessionEnded`.
 * A mutation started after signing in again behaves normally.
 */
/**
 * The options `useAppMutation` takes: those of `useMutation` without `retry` (a write is sent once; the query client never
 * retries), `scope` (a scoped mutation waits in a queue and could be sent after the session ended), `networkMode` (the query
 * client's "always" must hold: "online" would pause a write until the network returns, perhaps under another session) and
 * `throwOnError` (errors are shown on the page, never thrown to an error boundary that would replace it).
 */
export type AppMutationOptions<TData = unknown, TError = DefaultError, TVariables = void, TOnMutateResult = unknown> = Omit<
  UseMutationOptions<TData, TError, TVariables, TOnMutateResult>,
  "retry" | "scope" | "networkMode" | "throwOnError"
>;

export function useAppMutation<TData = unknown, TError = DefaultError, TVariables = void, TOnMutateResult = unknown>(
  options: AppMutationOptions<TData, TError, TVariables, TOnMutateResult>,
): UseMutationResult<TData, TError, TVariables, TOnMutateResult> {
  const result = useMutation(options);
  const { mutate: rawMutate, mutateAsync: rawMutateAsync } = result;

  type Rest = Parameters<typeof rawMutate>;

  const mutate = useCallback(
    (...rest: Rest) => {
      rawMutate(...guardArguments<Rest>(rest, currentSessionGeneration()));
    },
    [rawMutate],
  );

  const mutateAsync = useCallback(
    async (...rest: Rest) => {
      const started = currentSessionGeneration();
      try {
        return await rawMutateAsync(...guardArguments<Rest>(rest, started));
      } catch (error) {
        if (started !== currentSessionGeneration()) {
          throw new SessionEndedError();
        }
        throw error;
      }
    },
    [rawMutateAsync],
  );

  return { ...result, mutate, mutateAsync };
}
