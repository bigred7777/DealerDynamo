import { MutationObserver } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { describe, expect, expectTypeOf, it, vi } from "vitest";
import { problemResponse, testAntiforgeryToken } from "../test/handlers";
import { server } from "../test/server";
import { api, apiForSession, clientForTests, readApi, resetAntiforgery, type ClientPaths } from "./client";
import { impersonationHeaders } from "./impersonation";
import { ApiError, NetworkError, toApiError } from "./problem";
import { createQueryClient, currentSessionGeneration, markSessionEnded, onUnauthorized, queryClient, SessionEndedError } from "./queryClient";

const tenantId = "00000000-0000-4000-8000-000000000001";

/** Counts the antiforgery token requests and answers each with a numbered token. */
function countTokenRequests(): { count: () => number } {
  let count = 0;
  server.use(
    http.get("/api/account/antiforgery", () => {
      count += 1;
      return HttpResponse.json({ token: `test-token-${String(count)}` });
    }),
  );
  return { count: () => count };
}

/** A query function the way screens write them: a refused request becomes an ApiError. */
async function getTenant(): Promise<unknown> {
  const { data, error, response } = await api.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } } });
  if (error !== undefined || !response.ok) {
    throw toApiError(response, error);
  }
  return data;
}

describe("api client", () => {
  it("Non_get_requests_carry_the_antiforgery_token", async () => {
    const seen: { method: string; token: string | null }[] = [];
    server.use(
      http.get("/ops/tenants/:tenantId", ({ request }) => {
        seen.push({ method: request.method, token: request.headers.get("X-CSRF-TOKEN") });
        return HttpResponse.json({});
      }),
      http.post("/api/account/logout", ({ request }) => {
        seen.push({ method: request.method, token: request.headers.get("X-CSRF-TOKEN") });
        return new HttpResponse(null, { status: 204 });
      }),
    );

    await api.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } } });
    const { response } = await api.POST("/api/account/logout");

    expect(response.status).toBe(204);
    expect(seen).toEqual([
      { method: "GET", token: null },
      { method: "POST", token: testAntiforgeryToken },
    ]);
  });

  it("Requests_are_same_origin_with_credentials", async () => {
    let credentials: RequestCredentials | undefined;
    server.use(
      http.post("/api/account/logout", ({ request }) => {
        credentials = request.credentials;
        return new HttpResponse(null, { status: 204 });
      }),
    );
    await api.POST("/api/account/logout");
    expect(credentials).toBe("same-origin");
  });

  it("Requests_with_the_impersonation_headers_never_follow_a_redirect_and_others_are_unchanged", async () => {
    const fetchSpy = vi.spyOn(globalThis, "fetch");
    server.use(http.get("/api/admin/overview", () => HttpResponse.json({})));
    try {
      await readApi.GET("/api/admin/overview", { params: { header: impersonationHeaders(tenantId, "00000000-0000-4000-8000-000000000002") } });
      await readApi.GET("/api/admin/overview");
      expect(fetchSpy.mock.calls.map((call) => [call[0] instanceof Request ? call[0].headers.has("X-Impersonate-Tenant") : undefined, call[1]])).toEqual([
        [true, { redirect: "error" }],
        [false, undefined],
      ]);
    } finally {
      fetchSpy.mockRestore();
    }
  });

  it("Token_is_fetched_once_and_reused", async () => {
    const tokens = countTokenRequests();
    const sent: (string | null)[] = [];
    server.use(
      http.post("/api/account/logout", ({ request }) => {
        sent.push(request.headers.get("X-CSRF-TOKEN"));
        return new HttpResponse(null, { status: 204 });
      }),
    );

    // Two at once share one token request; a later one reuses the token.
    await Promise.all([api.POST("/api/account/logout"), api.POST("/api/account/logout")]);
    await api.POST("/api/account/logout");

    expect(tokens.count()).toBe(1);
    expect(sent).toEqual(["test-token-1", "test-token-1", "test-token-1"]);

    // Sign-out forgets the token: the next write asks for a new one.
    resetAntiforgery();
    await api.POST("/api/account/logout");
    expect(tokens.count()).toBe(2);
    expect(sent.at(-1)).toBe("test-token-2");
  });

  it("Stale_token_is_refetched_once", async () => {
    const tokens = countTokenRequests();
    const attempts: { token: string | null; body: unknown }[] = [];
    server.use(
      http.post("/api/account/login", async ({ request }) => {
        attempts.push({ token: request.headers.get("X-CSRF-TOKEN"), body: await request.json() });
        return request.headers.get("X-CSRF-TOKEN") === "test-token-1"
          ? problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.")
          : HttpResponse.json({ requiresTwoFactor: true, mfaEnrollmentRequired: false });
      }),
    );

    const body = { email: "operator@example.test", password: "not-a-real-password" };
    const { response } = await api.POST("/api/account/login", { body });

    expect(response.status).toBe(200);
    expect(tokens.count()).toBe(2);
    // The retry replays the same body with the new token.
    expect(attempts).toEqual([
      { token: "test-token-1", body },
      { token: "test-token-2", body },
    ]);
  });

  it("Stale_token_is_retried_only_once", async () => {
    const tokens = countTokenRequests();
    let attempts = 0;
    server.use(
      http.post("/api/account/logout", () => {
        attempts += 1;
        return problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.");
      }),
    );

    const { response, error } = await api.POST("/api/account/logout");

    expect(response.status).toBe(400);
    expect(toApiError(response, error).type).toBe("https://dealer-platform/errors/antiforgery-invalid");
    expect(attempts).toBe(2);
    expect(tokens.count()).toBe(2);
  });

  it("A stale-token refusal that arrives after the session ended is not replayed", async () => {
    const tokens = countTokenRequests();
    let attempts = 0;
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    server.use(
      http.post("/api/account/logout", async () => {
        attempts += 1;
        await held;
        return problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.");
      }),
    );

    const sent = api.POST("/api/account/logout").catch((e: unknown) => e);
    await vi.waitFor(() => {
      expect(attempts).toBe(1);
    });
    // The session ends (sign-out or expiry) while the write is waiting; the next account may already have a token.
    markSessionEnded();
    release();
    const failure = await sent;

    expect(failure).toBeInstanceOf(SessionEndedError);
    expect(attempts).toBe(1);
    expect(tokens.count()).toBe(1);
  });

  it("A write whose token arrives after the session ended is never sent", async () => {
    let tokenRequests = 0;
    let releaseToken: () => void = () => undefined;
    const tokenHeld = new Promise<void>((resolve) => {
      releaseToken = resolve;
    });
    let attempts = 0;
    server.use(
      http.get("/api/account/antiforgery", async () => {
        tokenRequests += 1;
        await tokenHeld;
        return HttpResponse.json({ token: "test-token-session-a" });
      }),
      http.post("/api/account/logout", () => {
        attempts += 1;
        return problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.");
      }),
    );

    // Session A starts a write; its token request hangs.
    const sent = api.POST("/api/account/logout").catch((e: unknown) => e);
    await vi.waitFor(() => {
      expect(tokenRequests).toBe(1);
    });
    // A ends and B signs in (the app resets the token on both); only then does A's token arrive.
    markSessionEnded();
    resetAntiforgery();
    releaseToken();
    const failure = await sent;

    expect(failure).toBeInstanceOf(SessionEndedError);
    expect(attempts).toBe(0);
  });

  /** The API's answer to a write whose token is missing or stale. */
  const staleToken = () => problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.");
  const statusBody = { status: "Active" as const, reason: "" };

  it("A write refused for its token is not replayed when the session ends while the replacement token is fetched", async () => {
    let tokenRequests = 0;
    let releaseToken: () => void = () => undefined;
    const tokenHeld = new Promise<void>((resolve) => {
      releaseToken = resolve;
    });
    let attempts = 0;
    server.use(
      http.get("/api/account/antiforgery", async () => {
        tokenRequests += 1;
        if (tokenRequests === 2) {
          await tokenHeld;
        }
        return HttpResponse.json({ token: `test-token-${String(tokenRequests)}` });
      }),
      http.post("/api/account/logout", () => {
        attempts += 1;
        return staleToken();
      }),
    );

    // Session A's write is refused for its token; the replacement token request hangs.
    const sent = api.POST("/api/account/logout").catch((e: unknown) => e);
    await vi.waitFor(() => {
      expect(tokenRequests).toBe(2);
    });
    expect(attempts).toBe(1);
    // A ends (the app marks the session ended and resets the token); only then does the replacement token arrive.
    markSessionEnded();
    resetAntiforgery();
    releaseToken();
    const failure = await sent;

    expect(failure).toBeInstanceOf(SessionEndedError);
    expect(attempts).toBe(1);
  });

  it("A write refused for its token is not replayed under the next session, whose own writes go out with its own token", async () => {
    let tokenRequests = 0;
    let releaseToken: () => void = () => undefined;
    const tokenHeld = new Promise<void>((resolve) => {
      releaseToken = resolve;
    });
    const statusWrites: (string | null)[] = [];
    const flagWrites: (string | null)[] = [];
    server.use(
      http.get("/api/account/antiforgery", async () => {
        tokenRequests += 1;
        const mine = tokenRequests;
        if (mine === 2) {
          // The replacement token for session A's write. By the time it is answered the browser holds session B's cookies.
          await tokenHeld;
        }
        return HttpResponse.json({ token: `test-token-${String(mine)}` });
      }),
      http.post("/ops/tenants/:tenantId/status", ({ request }) => {
        statusWrites.push(request.headers.get("X-CSRF-TOKEN"));
        return staleToken();
      }),
      http.post("/ops/tenants/:tenantId/feature-flags", ({ request }) => {
        flagWrites.push(request.headers.get("X-CSRF-TOKEN"));
        return HttpResponse.json({});
      }),
    );

    // Session A's write is refused for its token; the replacement token request hangs.
    const sentByA = api.POST("/ops/tenants/{tenantId}/status", { params: { path: { tenantId } }, body: statusBody }).catch((e: unknown) => e);
    await vi.waitFor(() => {
      expect(tokenRequests).toBe(2);
    });
    // A ends, then B signs in (the app resets the token on both) and B writes: it does not wait on A's token request.
    markSessionEnded();
    resetAntiforgery();
    resetAntiforgery();
    const sentByB = await api.POST("/ops/tenants/{tenantId}/feature-flags", { params: { path: { tenantId } }, body: { module: "crm", enabled: true } });
    expect(sentByB.response.status).toBe(200);
    expect(tokenRequests).toBe(3);
    // Only now is A's replacement token answered.
    releaseToken();
    const failure = await sentByA;

    expect(failure).toBeInstanceOf(SessionEndedError);
    expect(statusWrites).toEqual(["test-token-1"]);
    // The late token was not kept: B's next write still carries B's token, with no new token request.
    await api.POST("/ops/tenants/{tenantId}/feature-flags", { params: { path: { tenantId } }, body: { module: "crm", enabled: true } });
    expect(flagWrites).toEqual(["test-token-3", "test-token-3"]);
    expect(tokenRequests).toBe(3);
  });

  it("A refused replacement token is not reported to a write whose session ended while it was fetched", async () => {
    let tokenRequests = 0;
    let releaseToken: () => void = () => undefined;
    const tokenHeld = new Promise<void>((resolve) => {
      releaseToken = resolve;
    });
    let attempts = 0;
    server.use(
      http.get("/api/account/antiforgery", async () => {
        tokenRequests += 1;
        if (tokenRequests === 1) {
          return HttpResponse.json({ token: "test-token-1" });
        }
        await tokenHeld;
        return problemResponse(401, "unauthenticated", "Sign-in required.");
      }),
      http.post("/api/account/logout", () => {
        attempts += 1;
        return staleToken();
      }),
    );

    const sent = api.POST("/api/account/logout").catch((e: unknown) => e);
    await vi.waitFor(() => {
      expect(tokenRequests).toBe(2);
    });
    markSessionEnded();
    resetAntiforgery();
    releaseToken();

    // A late result like any other: not the token request's 401, which says nothing about this write.
    expect(await sent).toBeInstanceOf(SessionEndedError);
    expect(attempts).toBe(1);
  });

  it("A token requested under one session is neither kept for nor shared with the next session's writes", async () => {
    let tokenRequests = 0;
    let releaseToken: () => void = () => undefined;
    const tokenHeld = new Promise<void>((resolve) => {
      releaseToken = resolve;
    });
    const statusWrites: (string | null)[] = [];
    const flagWrites: (string | null)[] = [];
    server.use(
      http.get("/api/account/antiforgery", async () => {
        tokenRequests += 1;
        const mine = tokenRequests;
        if (mine === 1) {
          await tokenHeld;
        }
        return HttpResponse.json({ token: `test-token-${String(mine)}` });
      }),
      http.post("/ops/tenants/:tenantId/status", ({ request }) => {
        statusWrites.push(request.headers.get("X-CSRF-TOKEN"));
        return HttpResponse.json({});
      }),
      http.post("/ops/tenants/:tenantId/feature-flags", ({ request }) => {
        flagWrites.push(request.headers.get("X-CSRF-TOKEN"));
        return HttpResponse.json({});
      }),
    );
    const flag = () => api.POST("/ops/tenants/{tenantId}/feature-flags", { params: { path: { tenantId } }, body: { module: "crm", enabled: true } });

    // Two of session A's writes wait on one token request, which hangs.
    const first = api.POST("/ops/tenants/{tenantId}/status", { params: { path: { tenantId } }, body: statusBody }).catch((e: unknown) => e);
    const second = api.POST("/ops/tenants/{tenantId}/status", { params: { path: { tenantId } }, body: statusBody }).catch((e: unknown) => e);
    await vi.waitFor(() => {
      expect(tokenRequests).toBe(1);
    });
    // A ends and B signs in. B's write starts its own token request instead of joining A's.
    markSessionEnded();
    resetAntiforgery();
    resetAntiforgery();
    await flag();
    expect(tokenRequests).toBe(2);
    // A's token arrives late: neither of A's writes is sent, and the token is not stored over B's.
    releaseToken();
    expect(await first).toBeInstanceOf(SessionEndedError);
    expect(await second).toBeInstanceOf(SessionEndedError);
    await flag();

    expect(statusWrites).toEqual([]);
    expect(flagWrites).toEqual(["test-token-2", "test-token-2"]);
    expect(tokenRequests).toBe(2);
  });

  it("A session that ends after the last check and before the request leaves is caught at the point of sending", async () => {
    countTokenRequests();
    let attempts = 0;
    server.use(
      http.post("/api/account/logout", () => {
        attempts += 1;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    // A request's own middleware runs after the antiforgery middleware and before the fetch: the last moment before sending.
    const failure: unknown = await clientForTests()
      .POST("/api/account/logout", {
        middleware: [
          {
            onRequest() {
              markSessionEnded();
              return undefined;
            },
          },
        ],
      })
      .catch((e: unknown) => e);

    expect(failure).toBeInstanceOf(SessionEndedError);
    expect(attempts).toBe(0);
    // The next session's write is not affected.
    const { response } = await api.POST("/api/account/logout");
    expect(response.status).toBe(204);
    expect(attempts).toBe(1);
  });

  it("A write that reaches the point of sending without a session is not sent", async () => {
    countTokenRequests();
    let attempts = 0;
    server.use(
      http.post("/api/account/logout", () => {
        attempts += 1;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    // A later middleware swaps the request for another one, which the antiforgery middleware never saw.
    const failure: unknown = await clientForTests()
      .POST("/api/account/logout", { middleware: [{ onRequest: ({ request }) => new Request(request) }] })
      .catch((e: unknown) => e);

    expect(failure).toBeInstanceOf(Error);
    expect((failure as Error).message).toBe("A write was not bound to a session.");
    expect(attempts).toBe(0);
  });

  it("Signing in does not stop the sign-in request's own replay or the first write after it", async () => {
    const tokens = countTokenRequests();
    const logins: (string | null)[] = [];
    const writes: (string | null)[] = [];
    server.use(
      http.post("/api/account/login", ({ request }) => {
        logins.push(request.headers.get("X-CSRF-TOKEN"));
        return request.headers.get("X-CSRF-TOKEN") === "test-token-1"
          ? staleToken()
          : HttpResponse.json({ requiresTwoFactor: false, mfaEnrollmentRequired: false });
      }),
      http.post("/ops/tenants/:tenantId/status", ({ request }) => {
        writes.push(request.headers.get("X-CSRF-TOKEN"));
        return HttpResponse.json({});
      }),
    );

    // An earlier session ended in this page; then the person signs in again.
    markSessionEnded();
    resetAntiforgery();
    const login = await api.POST("/api/account/login", { body: { email: "operator@example.test", password: "not-a-real-password" } });
    // What the sign-in page does on success: the token was the signed-out visitor's.
    resetAntiforgery();
    const write = await api.POST("/ops/tenants/{tenantId}/status", { params: { path: { tenantId } }, body: statusBody });

    expect(login.response.status).toBe(200);
    expect(logins).toEqual(["test-token-1", "test-token-2"]);
    expect(write.response.status).toBe(200);
    expect(writes).toEqual(["test-token-3"]);
    expect(tokens.count()).toBe(3);
  });

  it("Requests that change nothing are sent whatever happens to the session", async () => {
    let tokenRequests = 0;
    let reads = 0;
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    server.use(
      http.get("/api/account/antiforgery", () => {
        tokenRequests += 1;
        return HttpResponse.json({ token: "test-token-1" });
      }),
      http.get("/ops/tenants/:tenantId", async () => {
        reads += 1;
        await held;
        return HttpResponse.json({ id: tenantId });
      }),
    );

    const read = api.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } } });
    await vi.waitFor(() => {
      expect(reads).toBe(1);
    });
    markSessionEnded();
    release();
    const { response } = await read;
    // And one sent by a request's own middleware-ended session: a GET is not bound to a session.
    const after = await clientForTests().GET("/ops/tenants/{tenantId}", {
      params: { path: { tenantId } },
      middleware: [
        {
          onRequest() {
            markSessionEnded();
            return undefined;
          },
        },
      ],
    });

    expect(response.status).toBe(200);
    expect(after.response.status).toBe(200);
    expect(reads).toBe(2);
    expect(tokenRequests).toBe(0);
  });

  it("Stale_token_retry_replays_a_non_json_body", async () => {
    countTokenRequests();
    const received: { token: string | null; note: FormDataEntryValue | null; file: string | undefined }[] = [];
    server.use(
      http.post("/api/account/login", async ({ request }) => {
        const form = await request.formData();
        const file = form.get("file");
        received.push({ token: request.headers.get("X-CSRF-TOKEN"), note: form.get("note"), file: file !== null && typeof file !== "string" ? await file.text() : undefined });
        return request.headers.get("X-CSRF-TOKEN") === "test-token-1"
          ? problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.")
          : HttpResponse.json({ requiresTwoFactor: true, mfaEnrollmentRequired: false });
      }),
    );
    const form = new FormData();
    form.append("note", "replayed text");
    form.append("file", new File(["line one\nline two"], "notes.txt", { type: "text/plain" }));

    // A body the JSON serializer does not make: a multipart form with a file.
    const { response } = await api.POST("/api/account/login", { body: form as unknown as { email: string; password: string } });

    expect(response.status).toBe(200);
    expect(received).toEqual([
      { token: "test-token-1", note: "replayed text", file: "line one\nline two" },
      { token: "test-token-2", note: "replayed text", file: "line one\nline two" },
    ]);
  });

  it("Token_response_that_is_not_json_is_not_understood", async () => {
    server.use(
      http.get("/api/account/antiforgery", () => new HttpResponse("<html>quoted page text</html>", { headers: { "Content-Type": "text/html" } })),
    );
    const failure: unknown = await api.POST("/api/account/logout").catch((e: unknown) => e);
    expect(failure).toBeInstanceOf(Error);
    expect(failure).not.toBeInstanceOf(SyntaxError);
    expect((failure as Error).message).toBe("The antiforgery token response was not understood.");
  });

  it("Other_refusals_are_never_retried", async () => {
    const tokens = countTokenRequests();
    const counts = { validation: 0, conflict: 0, server: 0, network: 0 };
    server.use(
      http.post("/ops/tenants/:tenantId/status", () => {
        counts.validation += 1;
        return problemResponse(400, "validation-failed", "The request is not valid.", { errors: { reason: "Required." } });
      }),
      http.post("/ops/tenants/:tenantId/feature-flags", () => {
        counts.conflict += 1;
        return problemResponse(409, "conflict", "Conflict.");
      }),
      http.post("/api/account/logout", () => {
        counts.server += 1;
        return problemResponse(500, "server-error", "An unexpected error occurred.");
      }),
      http.post("/api/account/password/forgot", () => {
        counts.network += 1;
        return HttpResponse.error();
      }),
    );

    await api.POST("/ops/tenants/{tenantId}/status", { params: { path: { tenantId } }, body: { status: "Active", reason: "" } });
    await api.POST("/ops/tenants/{tenantId}/feature-flags", { params: { path: { tenantId } }, body: { module: "crm", enabled: true } });
    await api.POST("/api/account/logout");
    await expect(api.POST("/api/account/password/forgot", { body: { email: "operator@example.test" } })).rejects.toBeInstanceOf(NetworkError);

    expect(counts).toEqual({ validation: 1, conflict: 1, server: 1, network: 1 });
    expect(tokens.count()).toBe(1);
  });

  it("Unauthorized_calls_the_registered_handler", async () => {
    const handler = vi.fn();
    const unsubscribe = onUnauthorized(handler);
    server.use(
      http.get("/ops/tenants/:tenantId", () => problemResponse(401, "unauthenticated", "Sign-in required.")),
      http.post("/api/account/logout", () => problemResponse(401, "unauthenticated", "Sign-in required.")),
    );

    // From a query...
    await expect(queryClient.query({ queryKey: ["tenant", tenantId], queryFn: getTenant, retry: false })).rejects.toMatchObject({
      status: 401,
    });
    expect(handler).toHaveBeenCalledTimes(1);

    // ...and from a direct write.
    await api.POST("/api/account/logout");
    expect(handler).toHaveBeenCalledTimes(2);

    unsubscribe();
    await api.POST("/api/account/logout");
    expect(handler).toHaveBeenCalledTimes(2);
  });

  it("Sign_in_refusals_do_not_call_the_unauthorized_handler", async () => {
    const handler = vi.fn();
    const unsubscribe = onUnauthorized(handler);
    server.use(
      http.post("/api/account/login", () => problemResponse(401, "invalid-credentials", "Sign-in failed.")),
      http.post("/api/account/login/2fa", () => problemResponse(401, "invalid-code", "The code is not valid.")),
    );

    const login = await api.POST("/api/account/login", {
      body: { email: "operator@example.test", password: "not-a-real-password" },
    });
    const twoFactor = await api.POST("/api/account/login/2fa", { body: { code: "000000", rememberMachine: false } });

    expect([login.response.status, twoFactor.response.status]).toEqual([401, 401]);
    expect(handler).not.toHaveBeenCalled();
    unsubscribe();
  });

  it("Unauthorized_token_request_is_reported_once_and_not_retried", async () => {
    const handler = vi.fn();
    const unsubscribe = onUnauthorized(handler);
    let tokenRequests = 0;
    let writes = 0;
    server.use(
      http.get("/api/account/antiforgery", () => {
        tokenRequests += 1;
        return problemResponse(401, "unauthenticated", "Sign-in required.");
      }),
      http.post("/api/account/logout", () => {
        writes += 1;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const [first, second] = await Promise.all([api.POST("/api/account/logout"), api.POST("/api/account/logout")]);

    expect([first.response.status, second.response.status]).toEqual([401, 401]);
    expect(toApiError(first.response, first.error).status).toBe(401);
    expect(tokenRequests).toBe(1);
    expect(writes).toBe(0);
    expect(handler).toHaveBeenCalledTimes(1);
    unsubscribe();
  });

  describe("a client for one session", () => {
    const logoutCounter = () => {
      let attempts = 0;
      server.use(
        http.post("/api/account/logout", () => {
          attempts += 1;
          return new HttpResponse(null, { status: 204 });
        }),
      );
      return () => attempts;
    };

    it("sends its writes while that session is the current one, with the shared token", async () => {
      const tokens = countTokenRequests();
      const attempts = logoutCounter();
      const bound = apiForSession(currentSessionGeneration());

      await api.POST("/api/account/logout");
      const { response } = await bound.POST("/api/account/logout");
      await apiForSession(currentSessionGeneration()).POST("/api/account/logout");

      expect(response.status).toBe(204);
      expect(attempts()).toBe(3);
      expect(tokens.count()).toBe(1);
    });

    it("refuses a write at once when its session is no longer the current one: no token request, nothing sent", async () => {
      const tokens = countTokenRequests();
      const attempts = logoutCounter();
      const bound = apiForSession(currentSessionGeneration());
      markSessionEnded();
      resetAntiforgery();

      const failure: unknown = await bound.POST("/api/account/logout").catch((e: unknown) => e);

      expect(failure).toBeInstanceOf(SessionEndedError);
      expect(attempts()).toBe(0);
      expect(tokens.count()).toBe(0);
      // The module-level client reads the session when called, so it is not affected.
      expect((await api.POST("/api/account/logout")).response.status).toBe(204);
    });

    it("refuses a write whose session ends while its token is fetched", async () => {
      let tokenRequests = 0;
      let releaseToken: () => void = () => undefined;
      const tokenHeld = new Promise<void>((resolve) => {
        releaseToken = resolve;
      });
      server.use(
        http.get("/api/account/antiforgery", async () => {
          tokenRequests += 1;
          await tokenHeld;
          return HttpResponse.json({ token: "test-token-1" });
        }),
      );
      const attempts = logoutCounter();

      const sent = apiForSession(currentSessionGeneration()).POST("/api/account/logout").catch((e: unknown) => e);
      await vi.waitFor(() => {
        expect(tokenRequests).toBe(1);
      });
      markSessionEnded();
      resetAntiforgery();
      releaseToken();

      expect(await sent).toBeInstanceOf(SessionEndedError);
      expect(attempts()).toBe(0);
    });

    it("refuses a write whose session ends between the last check and the send", async () => {
      countTokenRequests();
      const attempts = logoutCounter();

      const failure: unknown = await clientForTests(currentSessionGeneration())
        .POST("/api/account/logout", {
          middleware: [
            {
              onRequest() {
                markSessionEnded();
                return undefined;
              },
            },
          ],
        })
        .catch((e: unknown) => e);

      expect(failure).toBeInstanceOf(SessionEndedError);
      expect(attempts()).toBe(0);
    });

    it("does not replay a refused write once its session has ended", async () => {
      countTokenRequests();
      let attempts = 0;
      let release: () => void = () => undefined;
      const held = new Promise<void>((resolve) => {
        release = resolve;
      });
      server.use(
        http.post("/api/account/logout", async () => {
          attempts += 1;
          await held;
          return problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.");
        }),
      );

      const sent = apiForSession(currentSessionGeneration()).POST("/api/account/logout").catch((e: unknown) => e);
      await vi.waitFor(() => {
        expect(attempts).toBe(1);
      });
      markSessionEnded();
      release();

      expect(await sent).toBeInstanceOf(SessionEndedError);
      expect(attempts).toBe(1);
    });

    it("refuses a read once its session has ended, while api and readApi still read", async () => {
      let reads = 0;
      server.use(
        http.get("/ops/tenants/:tenantId", () => {
          reads += 1;
          return HttpResponse.json({ id: tenantId });
        }),
      );
      const bound = apiForSession(currentSessionGeneration());
      const before = await bound.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } } });
      markSessionEnded();

      const failure: unknown = await bound.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } } }).catch((e: unknown) => e);
      await readApi.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } } });
      await api.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } } });

      expect(before.response.status).toBe(200);
      expect(failure).toBeInstanceOf(SessionEndedError);
      expect(reads).toBe(3);
    });

    it("refuses a read whose session ends between its check and the send", async () => {
      let reads = 0;
      server.use(
        http.get("/ops/tenants/:tenantId", () => {
          reads += 1;
          return HttpResponse.json({ id: tenantId });
        }),
      );

      const failure: unknown = await clientForTests(currentSessionGeneration())
        .GET("/ops/tenants/{tenantId}", {
          params: { path: { tenantId } },
          middleware: [
            {
              onRequest() {
                markSessionEnded();
                return undefined;
              },
            },
          ],
        })
        .catch((e: unknown) => e);

      expect(failure).toBeInstanceOf(SessionEndedError);
      expect(reads).toBe(0);
    });
  });

  describe("a request carries only params, body, parseAs, signal and cache no-store", () => {
    const fakes = () => {
      let attempts = 0;
      server.use(
        http.post("/api/account/logout", () => {
          attempts += 1;
          return new HttpResponse(null, { status: 204 });
        }),
        http.get("/ops/tenants/:tenantId", () => {
          attempts += 1;
          return HttpResponse.json({});
        }),
      );
      return () => attempts;
    };
    const refusedOptions: Record<string, unknown> = {
      fetch: (request: Request) => globalThis.fetch(request),
      middleware: [{ onRequest: () => undefined }],
      baseUrl: "https://other.example.test",
      Request,
      headers: { "X-CSRF-TOKEN": "test-callers-own-token" },
      bodySerializer: () => "test",
      querySerializer: () => "",
      pathSerializer: () => "/api/account/logout",
      method: "GET",
      credentials: "include",
      mode: "no-cors",
      keepalive: true,
      cache: "force-cache",
      "test-unknown-option": 1,
    };

    describe.each(["api", "apiForSession"] as const)("%s", (which) => {
      const client = () => (which === "api" ? api : apiForSession(currentSessionGeneration()));

      it.each(Object.keys(refusedOptions))("refuses %s on a write and a read, and sends nothing", async (option) => {
        const tokens = countTokenRequests();
        const attempts = fakes();
        // The option is not in the client's types; this is a caller that gets past them.
        const smuggled = { [option]: refusedOptions[option] };

        const write: unknown = await client().POST("/api/account/logout", smuggled).catch((e: unknown) => e);
        const read: unknown = await client().GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } }, ...smuggled }).catch((e: unknown) => e);

        for (const failure of [write, read]) {
          expect(failure).toBeInstanceOf(Error);
          expect((failure as Error).message).toBe(`A request cannot carry the option "${option}".`);
        }
        expect(attempts()).toBe(0);
        expect(tokens.count()).toBe(0);
      });

      it("takes params, body, parseAs and signal", async () => {
        countTokenRequests();
        const bodies: unknown[] = [];
        server.use(
          http.post("/ops/tenants/:tenantId/status", async ({ request }) => {
            bodies.push(await request.json());
            return HttpResponse.json({ id: "test-id" });
          }),
        );

        const { data, response } = await client().POST("/ops/tenants/{tenantId}/status", {
          params: { path: { tenantId } },
          body: { status: "Active", reason: "" },
          parseAs: "text",
          signal: new AbortController().signal,
        });

        expect(response.status).toBe(200);
        expect(data).toBe('{"id":"test-id"}');
        expect(bodies).toEqual([{ status: "Active", reason: "" }]);
      });

      it("takes cache no-store, and the request is sent so; any other cache mode is refused", async () => {
        server.use(http.get("/ops/tenants/:tenantId", () => HttpResponse.json({})));
        // The mock network rebuilds requests: the cache mode is read where the client hands the request to fetch.
        const sent = vi.spyOn(globalThis, "fetch");
        const modes = () => sent.mock.calls.map(([request]) => (request instanceof Request ? request.cache : "not a Request"));
        const { response } = await client().GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } }, cache: "no-store" });
        expect(response.status).toBe(200);
        expect(modes()).toEqual(["no-store"]);
        for (const other of ["default", "reload", "no-cache", "only-if-cached"]) {
          const smuggled = { cache: other } as Record<string, unknown>;
          const failure: unknown = await client().GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } }, ...smuggled }).catch((e: unknown) => e);
          expect((failure as Error).message).toBe('A request cannot carry the option "cache".');
        }
        expect(modes()).toHaveLength(1);
        sent.mockRestore();
      });
    });

    it("options the caller's object only inherits or hides do not get through either", async () => {
      countTokenRequests();
      const urls: string[] = [];
      server.use(
        http.post("/api/account/logout", ({ request }) => {
          urls.push(request.url);
          return new HttpResponse(null, { status: 204 });
        }),
      );
      const ran = vi.fn();
      const smuggled = { baseUrl: "https://other.example.test", middleware: [{ onRequest: ran }] };

      // Inherited and enumerable: seen and refused.
      const inherited: unknown = await api.POST("/api/account/logout", Object.create(smuggled) as Record<string, unknown>).catch((e: unknown) => e);
      expect(inherited).toBeInstanceOf(Error);
      expect((inherited as Error).message).toBe('A request cannot carry the option "baseUrl".');
      expect(urls).toEqual([]);

      // Own but not enumerable: seen and refused.
      const hiddenOwn = Object.defineProperty({}, "middleware", { value: smuggled.middleware, enumerable: false }) as Record<string, unknown>;
      const own: unknown = await apiForSession(currentSessionGeneration()).POST("/api/account/logout", hiddenOwn).catch((e: unknown) => e);
      expect((own as Error).message).toBe('A request cannot carry the option "middleware".');

      // Inherited and not enumerable: nothing lists it, and it never reaches openapi-fetch, which is given a new object.
      const hiddenProto = Object.defineProperties({}, {
        baseUrl: { value: smuggled.baseUrl, enumerable: false },
        middleware: { value: smuggled.middleware, enumerable: false },
      });
      const { response } = await api.POST("/api/account/logout", Object.create(hiddenProto) as Record<string, unknown>);
      expect(response.status).toBe(204);
      expect(urls).toEqual([`${globalThis.location.origin}/api/account/logout`]);
      expect(ran).not.toHaveBeenCalled();
    });

    it("a request's own fetch is refused by the middleware too, where the option check is not in front of it", async () => {
      countTokenRequests();
      const attempts = fakes();
      const own = vi.fn((request: Request) => globalThis.fetch(request));

      const write: unknown = await clientForTests().POST("/api/account/logout", { fetch: own }).catch((e: unknown) => e);
      const read: unknown = await clientForTests(currentSessionGeneration())
        .GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } }, fetch: own })
        .catch((e: unknown) => e);

      for (const failure of [write, read]) {
        expect(failure).toBeInstanceOf(Error);
        expect((failure as Error).message).toBe("A request cannot bring its own fetch.");
      }
      expect(own).not.toHaveBeenCalled();
      expect(attempts()).toBe(0);
    });

    it("the refused options are not in the client's types, and the client cannot be given middleware of its own", () => {
      const own = (request: Request) => globalThis.fetch(request);
      const never = [
        // @ts-expect-error a request cannot bring its own fetch
        () => api.POST("/api/account/logout", { fetch: own }),
        // @ts-expect-error nor can a session's client
        () => apiForSession(0).POST("/api/account/logout", { fetch: own }),
        // @ts-expect-error no middleware of its own
        () => api.POST("/api/account/logout", { middleware: [] }),
        // @ts-expect-error no other address
        () => api.POST("/api/account/logout", { baseUrl: "https://other.example.test" }),
        // @ts-expect-error no headers of its own (the API's headers go in params.header)
        () => api.POST("/api/account/logout", { headers: { "X-CSRF-TOKEN": "test-callers-own-token" } }),
        // @ts-expect-error no serializer of its own
        () => api.POST("/api/account/logout", { bodySerializer: () => "test" }),
        // @ts-expect-error no other credentials mode
        () => readApi.GET("/ops/tenants", { credentials: "include" }),
      ];
      // Never called: the lines above are checked by the compiler only.
      expect(never).toHaveLength(7);
      expectTypeOf(api).not.toHaveProperty("use");
      expectTypeOf(api).not.toHaveProperty("request");
      expectTypeOf(readApi).not.toHaveProperty("POST");
      expectTypeOf(readApi).not.toHaveProperty("PUT");
      expectTypeOf(readApi).not.toHaveProperty("PATCH");
      expectTypeOf(readApi).not.toHaveProperty("DELETE");
    });
  });

  it("Write_parameters_do_not_ask_for_the_antiforgery_header", () => {
    // The middleware adds the header, so callers never pass it; If-Match stays a caller's header.
    type EndHeader = ClientPaths["/ops/tenants/{tenantId}/entitlements/{entitlementId}/end"]["post"]["parameters"]["header"];
    expectTypeOf<EndHeader>().toEqualTypeOf<{ "If-Match": string }>();
    type LogoutParameters = ClientPaths["/api/account/logout"]["post"]["parameters"];
    expectTypeOf<LogoutParameters>().toHaveProperty("header");
    expectTypeOf<undefined>().toExtend<LogoutParameters["header"]>();
  });
});

describe("query client", () => {
  it("Mutations_are_never_retried", async () => {
    const client = createQueryClient({ retryDelay: 0 });
    let attempts = 0;
    server.use(
      http.post("/api/account/logout", () => {
        attempts += 1;
        return problemResponse(503, "service-unavailable", "Service unavailable.");
      }),
    );

    const observer = new MutationObserver(client, {
      mutationFn: async () => {
        const { response, error } = await api.POST("/api/account/logout");
        if (!response.ok) {
          throw toApiError(response, error);
        }
      },
    });

    await expect(observer.mutate()).rejects.toBeInstanceOf(ApiError);
    expect(attempts).toBe(1);
  });

  it("Queries_do_not_retry_4xx", async () => {
    const client = createQueryClient({ retryDelay: 0 });
    let attempts = 0;
    server.use(
      http.get("/ops/tenants/:tenantId", () => {
        attempts += 1;
        return problemResponse(404, "not-found", "The resource was not found.");
      }),
    );

    await expect(client.query({ queryKey: ["tenant", tenantId], queryFn: getTenant })).rejects.toMatchObject({ status: 404 });
    expect(attempts).toBe(1);
  });

  it("Queries_retry_5xx_twice", async () => {
    const client = createQueryClient({ retryDelay: 0 });
    let attempts = 0;
    server.use(
      http.get("/ops/tenants/:tenantId", () => {
        attempts += 1;
        return problemResponse(502, "server-error", "Bad gateway.");
      }),
    );

    await expect(client.query({ queryKey: ["tenant", tenantId], queryFn: getTenant })).rejects.toMatchObject({ status: 502 });
    expect(attempts).toBe(3);
  });

  it("Query_function_bugs_are_not_retried", async () => {
    const client = createQueryClient({ retryDelay: 0 });
    let runs = 0;
    const failure = client.query({
      queryKey: ["buggy"],
      queryFn: () => {
        runs += 1;
        throw new TypeError("Cannot read properties of undefined");
      },
    });
    await expect(failure).rejects.toBeInstanceOf(TypeError);
    expect(runs).toBe(1);
  });

  it("Aborted_requests_stay_abort_errors", async () => {
    server.use(http.get("/ops/tenants/:tenantId", () => HttpResponse.json({})));
    const controller = new AbortController();
    controller.abort();
    const failure: unknown = await api.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } }, signal: controller.signal }).catch((e: unknown) => e);
    expect(failure).not.toBeInstanceOf(NetworkError);
    expect((failure as Error).name).toBe("AbortError");
  });

  it("Queries_retry_failed_fetches_twice", async () => {
    const client = createQueryClient({ retryDelay: 0 });
    let attempts = 0;
    server.use(
      http.get("/ops/tenants/:tenantId", () => {
        attempts += 1;
        return HttpResponse.error();
      }),
    );

    await expect(client.query({ queryKey: ["tenant", tenantId], queryFn: getTenant })).rejects.toBeInstanceOf(NetworkError);
    expect(attempts).toBe(3);
  });

  it("Queries_retry_network_errors_twice_then_succeed", async () => {
    const client = createQueryClient({ retryDelay: 0 });
    let attempts = 0;
    server.use(
      http.get("/ops/tenants/:tenantId", () => {
        attempts += 1;
        return attempts < 3 ? HttpResponse.error() : HttpResponse.json({ id: tenantId });
      }),
    );

    await expect(client.query({ queryKey: ["tenant", tenantId], queryFn: getTenant })).resolves.toEqual({ id: tenantId });
    expect(attempts).toBe(3);
  });
});
