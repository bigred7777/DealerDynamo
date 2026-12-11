// The one place that may import useMutation (see the no-restricted-imports rule in eslint.config.js).
import {
  // eslint-disable-next-line no-restricted-imports
  useMutation,
  type DefaultError,
  type MutateOptions,
  type MutationFunctionContext,
  type UseMutationOptions,
  type UseMutationResult,
} from "@tanstack/react-query";
import { useCallback } from "react";
import { apiForSession, type ApiClient } from "./client";
import { currentSessionGeneration, isSessionEnded, mutationRunSession, SessionEndedError, startMutationIn } from "./queryClient";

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
 * A hook-level callback (`onSuccess`, `onError`, `onSettled`) that does nothing once its run's session has ended. TanStack Query
 * passes each of them the run's context object as the last argument; the session noted for it at `mutate()` is compared with the
 * current one. The query client also removes these callbacks from a late mutation (`createQueryClient`), but a re-render in
 * between puts them back, so this is the check that holds.
 */
function whileRunIsCurrent<Arguments extends unknown[], Result>(callback: (...rest: Arguments) => Result): (...rest: Arguments) => Result | undefined {
  return (...rest) => {
    const context: unknown = rest.at(-1);
    if (typeof context !== "object" || context === null || mutationRunSession(context) !== currentSessionGeneration()) {
      return undefined;
    }
    return callback(...rest);
  };
}

/** `mutate`'s arguments (variables, then per-call options) with the per-call callbacks guarded for the session `started`. */
function guardArguments<Rest extends unknown[]>(rest: Rest, started: number): Rest {
  // The callbacks are only passed through, so their exact types do not matter here.
  const [variables, callOptions] = rest as unknown as [unknown, MutateOptions<unknown, unknown, unknown> | undefined];
  const guarded = guardCallbacks(callOptions, started);
  return (guarded === undefined ? [variables] : [variables, guarded]) as unknown as Rest;
}

/** Per context handed to a mutation function: TanStack Query's own context object for that run. */
const runContexts = new WeakMap<object, MutationFunctionContext>();

/**
 * The run a mutation function's context belongs to: TanStack Query's own context object, the one its callbacks receive (the
 * mutation function gets a copy carrying `api`). For `mutationRunTag` and `mutationRunSession` from inside a mutation function.
 */
export function appMutationRunContext(handed: object): MutationFunctionContext | undefined {
  return runContexts.get(handed);
}

/** What a mutation function is called with besides its variables: TanStack Query's own context, and the client to write with. */
export interface AppMutationContext extends MutationFunctionContext {
  /**
   * The API client for this run. Its writes belong to the session `mutate()` was called in: after that session ends they fail with
   * `SessionEndedError` and are not sent, however long the mutation function waited first and however many writes it makes.
   */
  api: ApiClient;
}

/**
 * The options `useAppMutation` takes: those of `useMutation`, with a `mutationFn` that is handed the client to write with, and
 * without `retry` (a write is sent once; the query client never retries), `scope` (a scoped mutation waits in a queue and would
 * start after its `mutate()` call returned), `networkMode` (the query client's "always" must hold: "online" would pause a write
 * until the network returns) and `throwOnError` (errors are shown on the page, never thrown to an error boundary that would
 * replace it).
 */
export type AppMutationOptions<TData = unknown, TError = DefaultError, TVariables = void, TOnMutateResult = unknown> = Omit<
  UseMutationOptions<TData, TError, TVariables, TOnMutateResult>,
  "mutationFn" | "retry" | "scope" | "networkMode" | "throwOnError"
> & {
  mutationFn: (variables: TVariables, context: AppMutationContext) => Promise<TData>;
};

/**
 * `useMutation` for every screen: the same options and result, with every write bound to the session it was started in and late
 * results kept away from the screen.
 *
 * The session. `mutate` and `mutateAsync` read the current session before anything else happens, and everything about that run
 * uses that one reading. The mutation function is called with `(variables, { api })`: write through that `api`. If the session
 * has ended by the time the mutation function would run (an `onMutate` may await), it is not called. If it ends while the
 * mutation function is waiting, any write it then makes through `api` is refused and not sent.
 *
 * A mutation that is still waiting when the session ends (sign-out or expiry) and answers afterwards, with success or failure, is
 * a late result. For a late result:
 * - none of the hook's `onSuccess`, `onError` or `onSettled` runs (the query client removes them; see `createQueryClient`);
 * - none of the per-call callbacks given to `mutate(variables, { onSuccess, onError, onSettled })` runs (guarded here);
 * - `mutateAsync` rejects with `SessionEndedError`, whatever the answer was. A `mutateAsync` caller should show nothing for it:
 *   `catch (error) { if (isSessionEnded(error)) return; ... }`. This is the only place a screen needs `isSessionEnded`;
 * - the returned `error` is null and `isError` is false (the status reads "idle"), so a screen that renders `mutation.error`
 *   shows nothing for it.
 * A mutation started after signing in again behaves normally.
 */
export function useAppMutation<TData = unknown, TError = DefaultError, TVariables = void, TOnMutateResult = unknown>(
  options: AppMutationOptions<TData, TError, TVariables, TOnMutateResult>,
): UseMutationResult<TData, TError, TVariables, TOnMutateResult> {
  const { mutationFn, onSuccess, onError, onSettled, ...rest } = options;
  const result = useMutation<TData, TError, TVariables, TOnMutateResult>({
    ...rest,
    ...(onSuccess === undefined ? {} : { onSuccess: whileRunIsCurrent(onSuccess) }),
    ...(onError === undefined ? {} : { onError: whileRunIsCurrent(onError) }),
    ...(onSettled === undefined ? {} : { onSettled: whileRunIsCurrent(onSettled) }),
    mutationFn: async (variables, context) => {
      const session = mutationRunSession(context);
      if (session === undefined) {
        // Not started through this hook's mutate or mutateAsync (or not with the app's query client): no session to bind to.
        throw new Error("A mutation was started without a session.");
      }
      if (session !== currentSessionGeneration()) {
        // The session ended before the mutation function could run (for example while onMutate waited).
        throw new SessionEndedError();
      }
      try {
        const handed = { ...context, api: apiForSession(session) };
        runContexts.set(handed, context);
        return await mutationFn(variables, handed);
      } catch (error) {
        // Whatever a run fails with after its session ended, it is a late result: the mutation's error is `SessionEndedError`.
        if (session !== currentSessionGeneration()) {
          throw new SessionEndedError();
        }
        throw error;
      }
    },
  });
  const { mutate: rawMutate, mutateAsync: rawMutateAsync } = result;

  type Rest = Parameters<typeof rawMutate>;

  const mutate = useCallback(
    (...rest: Rest) => {
      const started = currentSessionGeneration();
      startMutationIn(started, () => {
        rawMutate(...guardArguments<Rest>(rest, started));
      });
    },
    [rawMutate],
  );

  const mutateAsync = useCallback(
    async (...rest: Rest) => {
      const started = currentSessionGeneration();
      try {
        return await startMutationIn(started, () => rawMutateAsync(...guardArguments<Rest>(rest, started)));
      } catch (error) {
        if (started !== currentSessionGeneration()) {
          throw new SessionEndedError();
        }
        throw error;
      }
    },
    [rawMutateAsync],
  );

  if (isSessionEnded(result.error)) {
    // A late result is not an error to show: the result reads as if the mutation had not been run.
    return { ...result, mutate, mutateAsync, error: null, failureReason: null, isError: false, isIdle: true, status: "idle" } as UseMutationResult<
      TData,
      TError,
      TVariables,
      TOnMutateResult
    >;
  }
  return { ...result, mutate, mutateAsync };
}
