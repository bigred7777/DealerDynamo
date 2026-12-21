import createClient, { type Client, type ClientPathsWithMethod, type FetchResponse, type MaybeOptionalInit, type Middleware } from "openapi-fetch";
import { checkImpersonationHeaders, impersonateTenantHeader } from "./impersonation";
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
 * The session each write (and its copy for the one retry) began in, and each read made through a session's client. `send` refuses
 * a request whose session is no longer the current one, whatever was awaited since it began. A read through `api` or `readApi`
 * has no entry and is always sent.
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
  // The impersonation headers travel only on the allow-list's operations, both or neither, judged on the request as it will be
  // sent: final method, normalized address and headers (after every middleware). Refused before anything reaches the network.
  checkImpersonationHeaders(request, origin());
  // The last check, in the same synchronous run as the fetch call: nothing can end the session between it and the bytes leaving.
  const session = boundSessions.get(request);
  if (session === undefined) {
    if (!safeMethods.has(request.method)) {
      // A write that did not come through the antiforgery middleware has no session to be checked against: never send it.
      throw new Error("A write was not bound to a session.");
    }
  } else if (session !== currentSessionGeneration()) {
    throw new SessionEndedError();
  }
  // A request with the impersonation headers (checked above: both or neither) never follows a redirect, so they cannot be carried
  // to another address. Every other request is sent as it is.
  const impersonated = request.headers.has(impersonateTenantHeader);
  try {
    return await (impersonated ? globalThis.fetch(request, { redirect: "error" }) : globalThis.fetch(request));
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
 * A write belongs to one session: the one given as `boundTo` (a mutation's client: the session `mutate()` was called in), or else
 * the current one when the write is made (`currentSessionGeneration()`, read before anything is awaited). The session is compared
 * with the current one when the write is made, after every await between there and a send (the first one or the retry), and once
 * more in `send` as it calls fetch. A write whose session has ended fails with `SessionEndedError` and is never sent or replayed
 * under the next session. Every client made here shares the token, the token request and the `writes` map.
 */
function antiforgery(boundTo: number | undefined): Middleware {
  return {
    async onRequest({ request, id, options }) {
      // openapi-fetch lets a single request name its own fetch, which would go around `send` and its checks: never allowed.
      if (options.fetch !== send) {
        throw new Error("A request cannot bring its own fetch.");
      }
      // Checked here too, before a write asks for its token: a refused request sends nothing at all. `send` checks again on what is
      // really sent (after any later middleware, and on the retry).
      checkImpersonationHeaders(request, origin());
      // The session this request belongs to: given, or read before anything is awaited.
      const session = boundTo ?? currentSessionGeneration();
      if (session !== currentSessionGeneration()) {
        // A mutation's request made after its session ended: a write asks for no token, and a read would return the next
        // account's data to the old session's code.
        throw new SessionEndedError();
      }
      if (safeMethods.has(request.method)) {
        if (boundTo !== undefined) {
          boundSessions.set(request, boundTo);
        }
        return undefined;
      }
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
}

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

type Method = "get" | "put" | "post" | "delete" | "patch";
type AnyMedia = `${string}/${string}`;

/**
 * The only options a request may carry. Everything else openapi-fetch or `fetch` would take is refused (see `restricted`). `cache` only
 * as "no-store", for an answer the browser must never keep (a customer's record): it can only make a request store less.
 */
const allowedOptions: ReadonlySet<string> = new Set(["params", "body", "parseAs", "signal", "cache"]);
/**
 * The options openapi-fetch and `fetch` know that a request may not carry, as types: its own `fetch`, `middleware`, `baseUrl` or
 * `Request` (each would go around `send` or the antiforgery middleware), `headers` (headers the API defines go in
 * `params.header`; the antiforgery header is the middleware's), the serializers, and the `RequestInit` fields other than `signal`.
 */
type RefusedOptions = {
  [Key in
    | "fetch"
    | "middleware"
    | "baseUrl"
    | "Request"
    | "headers"
    | "querySerializer"
    | "bodySerializer"
    | "pathSerializer"
    | "method"
    | "credentials"
    | "mode"
    | "redirect"
    | "referrer"
    | "referrerPolicy"
    | "integrity"
    | "keepalive"
    | "priority"
    | "window"
    | "duplex"]?: never;
};
type InitFor<Path extends keyof ClientPaths, M extends Method> = MaybeOptionalInit<ClientPaths[Path], M> & RefusedOptions & { cache?: "no-store" };
/** As openapi-fetch's own: the options are optional when the operation needs none. */
type InitArgument<Init> = object extends Init ? [(Init & Record<string, unknown>)?] : [Init & Record<string, unknown>];
type ApiMethod<M extends Method> = <Path extends ClientPathsWithMethod<Client<ClientPaths>, M>, Init extends InitFor<Path, M>>(
  url: Path,
  ...init: InitArgument<Init>
) => Promise<FetchResponse<Extract<ClientPaths[Path][M], Record<string | number, unknown>>, Init, AnyMedia>>;

/**
 * The typed API client as the app sees it: the five request methods, and nothing that could change how requests are sent (no
 * `use`; of the per-request options only `params`, `body`, `parseAs`, `signal` and `cache: "no-store"`). A refused request resolves with `error` (the
 * problem details) and `response`: turn them into an `ApiError` with `toApiError(response, error)`.
 */
export interface ApiClient {
  GET: ApiMethod<"get">;
  PUT: ApiMethod<"put">;
  POST: ApiMethod<"post">;
  DELETE: ApiMethod<"delete">;
  PATCH: ApiMethod<"patch">;
}

/** A client: same origin, with the sign-in cookies, sending through `send` only. Its requests belong to `boundTo`, if given. */
function rawClient(boundTo: number | undefined): Client<ClientPaths> {
  const client = createClient<ClientPaths>({ baseUrl: origin(), credentials: "same-origin", fetch: send });
  client.use(antiforgery(boundTo));
  return client;
}

/**
 * `method`, taking only the allowed options. A call whose options hold anything else is refused before anything is built or
 * sent. What reaches openapi-fetch is a new object with those and nothing more: it reads its options by destructuring, which
 * also sees inherited and non-enumerable properties, and those must not get through either.
 */
function restricted<Arguments extends unknown[], Result>(method: (...rest: Arguments) => Promise<Result>): (...rest: Arguments) => Promise<Result> {
  return (...rest) => {
    const init: unknown = rest[1];
    if (typeof init !== "object" || init === null) {
      return method(...([rest[0]] as unknown as Arguments));
    }
    const given = init as Record<string, unknown>;
    const names = new Set<string>(Object.getOwnPropertyNames(given));
    // Inherited enumerable properties too.
    for (const name in given) {
      names.add(name);
    }
    const refused = [...names].find((name) => !allowedOptions.has(name) || (name === "cache" && given[name] !== "no-store"));
    if (refused !== undefined) {
      // Rejected rather than thrown: callers await the call or chain on it.
      return Promise.reject(new Error(`A request cannot carry the option "${refused}".`));
    }
    const clean: Record<string, unknown> = {};
    for (const name of allowedOptions) {
      if (given[name] !== undefined) {
        clean[name] = given[name];
      }
    }
    return method(...([rest[0], clean] as unknown as Arguments));
  };
}

function makeClient(boundTo: number | undefined): ApiClient {
  const { GET, PUT, POST, DELETE, PATCH } = rawClient(boundTo);
  return { GET: restricted(GET), PUT: restricted(PUT), POST: restricted(POST), DELETE: restricted(DELETE), PATCH: restricted(PATCH) } as ApiClient;
}

/**
 * The client for code outside mutations: the sign-in and account pages, sign-out, and this folder. A write belongs to the session
 * that is current when the call is made. Screens do not import it (ESLint refuses): they read with `readApi` and write with the
 * client `useAppMutation` hands to the mutation function.
 */
export const api: ApiClient = makeClient(undefined);

/** The client for queries: it can only read. */
export const readApi: Pick<ApiClient, "GET"> = { GET: api.GET };

/**
 * A client whose requests belong to `session` (a reading of `currentSessionGeneration()`), however long after that reading they
 * are made. Once that session is no longer the current one, every request through it, write or read, fails with
 * `SessionEndedError` and is not sent. `useAppMutation` makes one per `mutate()` call; nothing else needs to.
 */
export function apiForSession(session: number): ApiClient {
  return makeClient(session);
}

/**
 * For tests only: ESLint lets no other file import it, and outside the test mode it throws. The same client without the option refusal, so a test can
 * give a request its own middleware (to act between the antiforgery middleware and the send) or body serializer. It still sends
 * through `send` with the antiforgery middleware, which refuses a request's own `fetch`.
 */
export function clientForTests(boundTo?: number): Client<ClientPaths> {
  // Vite replaces the mode when it builds, so in the built app this function only throws.
  if (import.meta.env.MODE !== "test") {
    throw new Error("clientForTests is for tests only.");
  }
  return rawClient(boundTo);
}
