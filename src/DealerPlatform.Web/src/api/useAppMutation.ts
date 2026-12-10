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
export function useAppMutation<TData = unknown, TError = DefaultError, TVariables = void, TOnMutateResult = unknown>(
  options: UseMutationOptions<TData, TError, TVariables, TOnMutateResult>,
): UseMutationResult<TData, TError, TVariables, TOnMutateResult> {
  const result = useMutation(options);
  const { mutate: rawMutate, mutateAsync: rawMutateAsync } = result;

  type Rest = Parameters<typeof rawMutate>;

  /** The same arguments with the per-call callbacks guarded for the session current now. */
  const guardArguments = (rest: Rest, started: number): Rest => {
    const [variables, callOptions] = rest;
    const guarded = guardCallbacks(callOptions, started);
    return (guarded === undefined ? [variables] : [variables, guarded]) as Rest;
  };

  const mutate = useCallback(
    (...rest: Rest) => {
      rawMutate(...guardArguments(rest, currentSessionGeneration()));
    },
    [rawMutate],
  );

  const mutateAsync = useCallback(
    async (...rest: Rest) => {
      const started = currentSessionGeneration();
      try {
        return await rawMutateAsync(...guardArguments(rest, started));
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
