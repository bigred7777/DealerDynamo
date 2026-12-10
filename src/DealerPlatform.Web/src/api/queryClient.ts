import { QueryClient } from "@tanstack/react-query";
import { ApiError } from "./problem";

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

/** Called by the API client on a 401; not for screens. */
export function notifyUnauthorized(): void {
  unauthorizedHandler?.();
}

/** How many times a failed query is tried again. */
const queryRetries = 2;

/** A query is retried after a network error (fetch throws a TypeError) or a 5xx, never after a 4xx or any other error. */
export function shouldRetryQuery(failureCount: number, error: unknown): boolean {
  if (failureCount >= queryRetries) {
    return false;
  }
  if (error instanceof ApiError) {
    return error.status >= 500;
  }
  return error instanceof TypeError;
}

export interface QueryClientOptions {
  /** Milliseconds between query retries; default TanStack Query's backoff. Tests pass 0. */
  retryDelay?: number;
}

/** A query client with the app's rules: queries retry per `shouldRetryQuery`, mutations never retry. */
export function createQueryClient({ retryDelay }: QueryClientOptions = {}): QueryClient {
  return new QueryClient({
    defaultOptions: {
      queries: { retry: shouldRetryQuery, ...(retryDelay === undefined ? {} : { retryDelay }) },
      mutations: { retry: false },
    },
  });
}

/** The app's query client. */
export const queryClient = createQueryClient();
