import createClient, { type Middleware } from "openapi-fetch";
import { NetworkError, problemType } from "./problem";
import { currentSessionGeneration, notifyUnauthorized, SessionEndedError } from "./queryClient";
import type { paths } from "./schema";

/** The header the API reads the antiforgery token from, on every state-changing request. */
const antiforgeryHeader = "X-CSRF-TOKEN";
const antiforgeryPath = "/api/account/antiforgery";
/** The API's answer to a missing or stale token: 400 with this problem type (and no other 400 uses it). */
const antiforgeryInvalid = problemType("antiforgery-invalid");
/** Sign-in requests: their 401 is the answer to the sign-in (wrong password or code), not a session that ended. */
const signInPaths: ReadonlySet<string> = new Set(["/api/account/login", "/api/account/login/2fa", "/api/account/login/recovery"]);
const safeMethods: ReadonlySet<string> = new Set(["GET", "HEAD", "OPTIONS", "TRACE"]);

type TokenResult = { token: string } | { refusal: Response };

// The token lives in this module's memory only: never in storage or a readable cookie (the API keeps its half in an HttpOnly cookie).
let token: string | undefined;
let pending: Promise<TokenResult> | undefined;
let generation = 0;

/** Forgets the antiforgery token (sign-out, tests); the next write fetches a new one. */
export function resetAntiforgery(): void {
  token = undefined;
  pending = undefined;
  generation += 1;
}

/**
 * The session each write (and its copy for the one retry) began in. `send` refuses a write whose session is no longer the current
 * one, whatever was awaited since the write began.
 */
const boundSessions = new WeakMap<Request, number>();

function origin(): string {
  return globalThis.location.origin;
}

/**
 * Sends a request; a fetch that fails without a response becomes a `NetworkError`. An aborted request keeps its `AbortError`. The
 * global fetch is looked up per request, so a test's mock network (installed after this module loads) sees every request.
 */
async function send(request: Request): Promise<Response> {
  // The last check, in the same synchronous run as the fetch call: nothing can end the session between it and the bytes leaving.
  if (!safeMethods.has(request.method)) {
    const session = boundSessions.get(request);
    if (session === undefined) {
      // A write that did not come through the antiforgery middleware has no session to be checked against: never send it.
      throw new Error("A write was not bound to a session.");
    }
    if (session !== currentSessionGeneration()) {
      throw new SessionEndedError();
    }
  }
  try {
    return await globalThis.fetch(request);
  } catch (error) {
    // By name: the DOMException class can differ between the page and the fetch implementation (as in tests).
    if (typeof error === "object" && error !== null && "name" in error && error.name === "AbortError") {
      throw error;
    }
    throw new NetworkError(error);
  }
}

async function fetchToken(): Promise<TokenResult> {
  const response = await send(
    new Request(origin() + antiforgeryPath, { method: "GET", credentials: "same-origin", headers: { Accept: "application/json" } }),
  );
  if (!response.ok) {
    // Reported once here, however many requests were waiting for the token; never retried.
    if (response.status === 401) {
      notifyUnauthorized();
    }
    return { refusal: response };
  }
  let body: unknown;
  try {
    body = await response.json();
  } catch {
    // Never pass the parser's message on: it can quote the response.
    throw new Error("The antiforgery token response was not understood.");
  }
  if (typeof body !== "object" || body === null || !("token" in body) || typeof body.token !== "string" || body.token === "") {
    throw new Error("The antiforgery token response was not understood.");
  }
  return { token: body.token };
}

/** The current token, fetching it once when there is none; requests that ask at the same time share one fetch. */
function currentToken(): Promise<TokenResult> {
  if (token !== undefined) {
    return Promise.resolve({ token });
  }
  if (pending === undefined) {
    const started = generation;
    const request = fetchToken()
      .then((result) => {
        if ("token" in result && started === generation) {
          token = result.token;
        }
        return result;
      })
      .finally(() => {
        if (pending === request) {
          pending = undefined;
        }
      });
    pending = request;
  }
  return pending;
}

async function isAntiforgeryRefusal(response: Response): Promise<boolean> {
  if (response.status !== 400) {
    return false;
  }
  try {
    const body: unknown = await response.clone().json();
    return typeof body === "object" && body !== null && "type" in body && body.type === antiforgeryInvalid;
  } catch {
    return false;
  }
}

function isSignIn(request: Request): boolean {
  return signInPaths.has(new URL(request.url).pathname);
}

/** Per request id: an unsent copy of the write (its body intact, for one retry), the token it carried and the session it began in. */
const writes = new Map<string, { copy: Request; token: string; session: number }>();

/**
 * Adds the antiforgery token to every state-changing request. A write the API refuses for a missing or stale token (a token is bound
 * to the signed-in user, so signing in makes the previous one stale) is retried once with a fresh token; no other refusal is retried.
 * A 401 calls the `onUnauthorized` handler, except from the sign-in requests.
 *
 * A write belongs to the session it began in (`currentSessionGeneration()`, read before anything is awaited). After every await
 * between there and a send (the first one or the retry) the session is compared again, and `send` compares once more as it calls
 * fetch. A write whose session has ended fails with `SessionEndedError` and is never sent or replayed under the next session.
 */
const antiforgery: Middleware = {
  async onRequest({ request, id }) {
    if (safeMethods.has(request.method)) {
      return undefined;
    }
    // The session this write belongs to: read before anything is awaited.
    const session = currentSessionGeneration();
    const result = await currentToken();
    if (session !== currentSessionGeneration()) {
      // The session ended while the token was on its way (the token may even be the old session's): never send the write.
      throw new SessionEndedError();
    }
    if ("refusal" in result) {
      // Answer with the token request's refusal; the write is not sent.
      return result.refusal.clone();
    }
    request.headers.set(antiforgeryHeader, result.token);
    // Copied before sending: a body can be read only once, and the retry must send the same one.
    const copy = request.clone();
    boundSessions.set(request, session);
    boundSessions.set(copy, session);
    writes.set(id, { copy, token: result.token, session });
    return request;
  },

  async onResponse({ request, response, id }) {
    const write = writes.get(id);
    writes.delete(id);
    if (write === undefined || !(await isAntiforgeryRefusal(response))) {
      if (response.status === 401 && !isSignIn(request)) {
        notifyUnauthorized();
      }
      return response;
    }

    // The session this write began in has ended (sign-out or expiry) while it waited: a fresh token would belong to whoever is
    // signed in now, so the write is not replayed. It fails as a late result, like the mutation guard's.
    if (write.session !== currentSessionGeneration()) {
      throw new SessionEndedError();
    }

    // Stale token: fetch a new one (unless another request already did) and retry this write once.
    if (token === write.token) {
      token = undefined;
    }
    const fresh = await currentToken();
    // The session ended (and the next may have begun) while the replacement token was on its way: that token, and the cookies the
    // browser now holds, belong to whoever is signed in now. Never replay the write. Nothing is awaited between here and `send`.
    if (write.session !== currentSessionGeneration()) {
      throw new SessionEndedError();
    }
    if ("refusal" in fresh) {
      return fresh.refusal.clone();
    }
    write.copy.headers.set(antiforgeryHeader, fresh.token);
    const retried = await send(write.copy);
    if (retried.status === 401 && !isSignIn(request)) {
      notifyUnauthorized();
    }
    return retried;
  },

  onError({ id }) {
    writes.delete(id);
  },
};

/** Removes the antiforgery header from the generated operation types: the middleware adds it, so callers never pass it. */
type WithoutAntiforgery<Header> = Omit<Header, typeof antiforgeryHeader>;
type HeaderParams<Header> = object extends WithoutAntiforgery<Header>
  ? { header?: WithoutAntiforgery<Header> }
  : { header: WithoutAntiforgery<Header> };
type ClientParameters<Params> = Params extends { header: infer Header } ? Omit<Params, "header"> & HeaderParams<Header> : Params;
type ClientOperation<Operation> = Operation extends { parameters: infer Params }
  ? Omit<Operation, "parameters"> & { parameters: ClientParameters<Params> }
  : Operation;
type ClientPathItem<Item> = { [Key in keyof Item]: Key extends "parameters" ? Item[Key] : ClientOperation<Item[Key]> };

/** The API's paths as the client takes them: the generated `paths`, without the antiforgery header the middleware adds. */
export type ClientPaths = { [Path in keyof paths]: ClientPathItem<paths[Path]> };

/**
 * The typed API client. Same origin, with the sign-in cookies. A refused request resolves with `error` (the problem details) and
 * `response`: turn them into an `ApiError` with `toApiError(response, error)`.
 */
export const api = createClient<ClientPaths>({
  baseUrl: origin(),
  credentials: "same-origin",
  fetch: send,
});
api.use(antiforgery);
