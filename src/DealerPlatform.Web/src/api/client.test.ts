import { MutationObserver } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { describe, expect, expectTypeOf, it, vi } from "vitest";
import { problemResponse, testAntiforgeryToken } from "../test/handlers";
import { server } from "../test/server";
import { api, resetAntiforgery, type ClientPaths } from "./client";
import { ApiError, NetworkError, toApiError } from "./problem";
import { createQueryClient, markSessionEnded, onUnauthorized, queryClient, SessionEndedError } from "./queryClient";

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
    const { response } = await api.POST("/api/account/login", { body: {}, bodySerializer: () => form });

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
