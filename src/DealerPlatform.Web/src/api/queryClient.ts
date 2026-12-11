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

/** Raised each time a session ends or starts in this page; see `markSessionEnded` and `markSessionStarted`. */
let sessionGeneration = 0;

/**
 * Called by `AuthProvider` the moment a session ends (sign-out, expiry, or a restricted session that expires). Every mutation that
 * started before this call and answers after it is a late result: see `createQueryClient` and `useAppMutation`.
 */
export function markSessionEnded(): void {
  sessionGeneration += 1;
}

/**
 * Called by `AuthProvider` the moment a sign-in succeeds (here or, as far as this tab is told, in another tab). A write that began
 * while nobody was signed in belongs to the signed-out visitor: it is not sent or replayed under the session that has just begun.
 */
export function markSessionStarted(): void {
  sessionGeneration += 1;
}

/** The current session's number; compare two readings to tell whether a session ended or started in between. */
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

/** The session a `mutate()` call that is being made right now was made in; set only for the length of that call. */
let startingSession: number | undefined;
/** Per mutation run (keyed by the context object TanStack Query makes for it): the session its `mutate()` call was made in. */
const runSessions = new WeakMap<object, number>();

/**
 * For `useAppMutation` only. Runs `start` (a `mutate` or `mutateAsync` call) so that the mutation it starts belongs to `session`.
 * TanStack Query calls the mutation cache's `onMutate` inside that call, before anything is awaited; `createQueryClient` notes the
 * session there, for the late-result guard and for `mutationRunSession`.
 */
export function startMutationIn<T>(session: number, start: () => T): T {
  startingSession = session;
  try {
    return start();
  } finally {
    startingSession = undefined;
  }
}

/**
 * For `useAppMutation` only. The session a mutation run belongs to, by the context its mutation function is called with;
 * undefined for a run that `startMutationIn` did not start.
 */
export function mutationRunSession(context: object): number | undefined {
  return runSessions.get(context);
}

/** The tag a `mutate()` call that is being made right now carries; set only for the length of that call. */
let startingTag: object | undefined;
/** Per mutation run (keyed by the context object TanStack Query makes for it): the tag its `mutate()` call carried. */
const runTags = new WeakMap<object, object>();

/**
 * Runs `start` (a `mutate` or `mutateAsync` call, made directly or through `useAppMutation`) so that the run it starts carries
 * `tag`, bound to the run in the mutation cache's `onMutate`, which TanStack Query calls inside that call before anything is
 * awaited (as for `startMutationIn`). The dealer area uses it to keep the area a write was started in, whatever renders follow.
 */
export function startMutationWithTag<T>(tag: object, start: () => T): T {
  const previous = startingTag;
  startingTag = tag;
  try {
    return start();
  } finally {
    startingTag = previous;
  }
}

/** The tag of a mutation run, by the context TanStack Query passes its callbacks; undefined when its `mutate()` call carried none. */
export function mutationRunTag(context: object): object | undefined {
  return runTags.get(context);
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
      onMutate: (_variables, mutation, context) => {
        // Called synchronously inside mutate(). A mutation made with useAppMutation hands over the session it read there.
        startedIn.set(mutation, startingSession ?? sessionGeneration);
        if (startingSession !== undefined) {
          runSessions.set(context, startingSession);
        }
        if (startingTag !== undefined) {
          runTags.set(context, startingTag);
        }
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
