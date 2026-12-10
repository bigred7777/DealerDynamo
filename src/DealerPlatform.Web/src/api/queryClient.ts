import { MutationCache, QueryClient } from "@tanstack/react-query";
import { ApiError, NetworkError } from "./problem";

type UnauthorizedHandler = () => void;

let unauthorizedHandler: UnauthorizedHandler | undefined;

/**
 * Registers the handler for a 401 from any API request (the session ended); it replaces the previous one. The API client calls
 * it, except for the sign-in requests themselves, whose 401 means wrong credentials or code. Returns a function that unregisters it.
 */
export function onUnauthorized(fn: UnauthorizedHandler): () => void {
  unauthorizedHandler = fn;
  return () => {
    if (unauthorizedHandler === fn) {
      unauthorizedHandler = undefined;
    }
  };
}

/** Forgets the registered handler; for tests, so one test's handler cannot reach the next. */
export function resetUnauthorized(): void {
  unauthorizedHandler = undefined;
}

/** Called by the API client on a 401; not for screens. */
export function notifyUnauthorized(): void {
  unauthorizedHandler?.();
}

/** How many times a failed query is tried again. */
const queryRetries = 2;

/**
 * A query is retried after a failed fetch (`NetworkError`, made by the API client) or a 5xx, never after a 4xx, an aborted request
 * or any other error (a bug in a query function is not retried).
 */
export function shouldRetryQuery(failureCount: number, error: unknown): boolean {
  if (failureCount >= queryRetries) {
    return false;
  }
  if (error instanceof ApiError) {
    return error.status >= 500;
  }
  return error instanceof NetworkError;
}

export interface QueryClientOptions {
  /** Milliseconds between query retries; default TanStack Query's backoff. Tests pass 0. */
  retryDelay?: number;
}

/** Counts sessions that have ended in this page; see `markSessionEnded`. */
let sessionGeneration = 0;

/**
 * Called by `AuthProvider` the moment a session ends (sign-out, expiry, or a restricted session that expires). Every mutation that
 * started before this call and answers after it is a late result: see `createQueryClient` and `useAppMutation`.
 */
export function markSessionEnded(): void {
  sessionGeneration += 1;
}

/** The current session's number; compare two readings to tell whether a session ended in between. */
export function currentSessionGeneration(): number {
  return sessionGeneration;
}

/**
 * The error a mutation fails with when the session it started in ended before its answer came back. Its result is dropped so it
 * cannot reach the next session's cache. The message is fixed and says nothing about the change.
 */
export class SessionEndedError extends Error {
  constructor() {
    super("The session ended before the change was confirmed.");
    this.name = "SessionEndedError";
  }
}

/** Whether an error is a late result from a session that has ended. Needed only by `mutateAsync` callers: show nothing for it. */
export function isSessionEnded(error: unknown): error is SessionEndedError {
  return error instanceof SessionEndedError;
}

/** A mutation as the cache hooks see it: its options can be replaced. */
interface GuardedMutation {
  options: object;
  setOptions: (options: never) => void;
}

/**
 * A query client with the app's rules: queries retry per `shouldRetryQuery`, mutations never retry.
 *
 * Late mutation results. The mutation cache notes the session each mutation starts in. TanStack Query runs the cache's own
 * `onSuccess` and `onError` before the mutation's callbacks. When the session has ended by then, the cache hook removes the
 * mutation's `onSuccess`, `onError` and `onSettled`, so no screen callback runs: no cache write, no optimistic rollback into the next
 * session's cache, no toast or banner. On the success path it also throws `SessionEndedError`, so the mutation ends as an error and
 * its data is never kept. (The error path must not throw: TanStack Query would report that as an unhandled rejection.) Per-call
 * callbacks passed to `mutate(variables, { ... })` belong to the component's observer, which this cannot reach: `useAppMutation`
 * covers those, and is the only way screens create mutations.
 */
export function createQueryClient({ retryDelay }: QueryClientOptions = {}): QueryClient {
  const startedIn = new WeakMap<object, number>();
  const isLate = (mutation: object) => {
    const started = startedIn.get(mutation);
    return started !== undefined && started !== sessionGeneration;
  };
  const silence = (mutation: GuardedMutation) => {
    mutation.setOptions({ ...mutation.options, onSuccess: undefined, onError: undefined, onSettled: undefined } as never);
  };
  return new QueryClient({
    mutationCache: new MutationCache({
      onMutate: (_variables, mutation) => {
        startedIn.set(mutation, sessionGeneration);
      },
      onSuccess: (_data, _variables, _onMutateResult, mutation) => {
        if (isLate(mutation)) {
          silence(mutation);
          throw new SessionEndedError();
        }
      },
      onError: (_error, _variables, _onMutateResult, mutation) => {
        if (isLate(mutation)) {
          silence(mutation);
        }
      },
    }),
    defaultOptions: {
      queries: { retry: shouldRetryQuery, ...(retryDelay === undefined ? {} : { retryDelay }) },
      // Never retried, and never paused to wait for the network: a queued mutation sent later could go out under the next
      // account's session.
      mutations: { retry: false, networkMode: "always" },
    },
  });
}

/** The app's query client. */
export const queryClient = createQueryClient();
