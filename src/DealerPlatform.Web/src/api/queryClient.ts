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
 * started before this call and finishes after it is treated as a late result: see `createQueryClient`.
 */
export function markSessionEnded(): void {
  sessionGeneration += 1;
}

/**
 * The error a mutation fails with when the session it started in has ended before its answer came back. Its result is dropped so it
 * cannot reach the next session's cache. The message is fixed and says nothing about the change.
 */
export class SessionEndedError extends Error {
  constructor() {
    super("The session ended before the change was confirmed.");
    this.name = "SessionEndedError";
  }
}

/** Whether a mutation's error is a late result from a session that has ended: show nothing for it (the person is signing in). */
export function isSessionEnded(error: unknown): error is SessionEndedError {
  return error instanceof SessionEndedError;
}

/**
 * A query client with the app's rules: queries retry per `shouldRetryQuery`, mutations never retry.
 *
 * Late mutation results: the mutation cache notes the session each mutation starts in. If the session has ended by the time the
 * mutation's answer arrives, the cache's own success hook (which TanStack Query runs before the mutation's `onSuccess`) throws
 * `SessionEndedError`, so the mutation's `onSuccess` and success-path `onSettled` never run, nothing it would have written reaches
 * the cache, and the mutation fails with that error instead. Every `useMutation` gets this without doing anything; a screen's
 * `onError` (or a `mutateAsync` caller) should ignore an error for which `isSessionEnded(error)` is true.
 */
export function createQueryClient({ retryDelay }: QueryClientOptions = {}): QueryClient {
  const startedIn = new WeakMap<object, number>();
  return new QueryClient({
    mutationCache: new MutationCache({
      onMutate: (_variables, mutation) => {
        startedIn.set(mutation, sessionGeneration);
      },
      onSuccess: (_data, _variables, _onMutateResult, mutation) => {
        const started = startedIn.get(mutation);
        if (started !== undefined && started !== sessionGeneration) {
          throw new SessionEndedError();
        }
      },
    }),
    defaultOptions: {
      queries: { retry: shouldRetryQuery, ...(retryDelay === undefined ? {} : { retryDelay }) },
      mutations: { retry: false },
    },
  });
}

/** The app's query client. */
export const queryClient = createQueryClient();
