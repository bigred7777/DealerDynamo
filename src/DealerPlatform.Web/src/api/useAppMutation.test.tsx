import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, renderHook, waitFor } from "@testing-library/react";
import { http, HttpResponse } from "msw";
import type { ReactNode } from "react";
import { describe, expect, expectTypeOf, it, vi } from "vitest";
import { problemResponse } from "../test/handlers";
import { server } from "../test/server";
import { resetAntiforgery, type ApiClient } from "./client";
import { ifMatch } from "./etag";
import { ApiError, toApiError } from "./problem";
import { createQueryClient, currentSessionGeneration, markSessionEnded, SessionEndedError } from "./queryClient";
import { useAppMutation } from "./useAppMutation";

const tenantId = "00000000-0000-4000-8000-000000000001";

/** A promise the test settles when it chooses. */
function deferred<T = void>() {
  let resolve: (value: T) => void = () => undefined;
  const promise = new Promise<T>((done) => {
    resolve = done;
  });
  return { promise, resolve };
}

function providers() {
  const client = createQueryClient({ retryDelay: 0 });
  const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  return { client, wrapper };
}

/** Records the writes the server fake received: "METHOD /path" each. */
function recordWrites() {
  const sent: string[] = [];
  const note = (request: Request) => {
    sent.push(`${request.method} ${new URL(request.url).pathname}`);
  };
  server.use(
    http.post("/ops/tenants/:tenantId/status", ({ request }) => {
      note(request);
      return HttpResponse.json({});
    }),
    http.post("/ops/tenants/:tenantId/feature-flags", ({ request }) => {
      note(request);
      return HttpResponse.json({});
    }),
  );
  return sent;
}

const statusPath = `POST /ops/tenants/${tenantId}/status`;
const flagPath = `POST /ops/tenants/${tenantId}/feature-flags`;
const setStatus = (api: ApiClient) => api.POST("/ops/tenants/{tenantId}/status", { params: { path: { tenantId } }, body: { status: "Active", reason: "" } });
const setFlag = (api: ApiClient) =>
  api.POST("/ops/tenants/{tenantId}/feature-flags", { params: { path: { tenantId } }, body: { module: "crm", enabled: true } });

/** What the app does when a session ends, and again when the next person signs in. */
function endSession({ nextSignsIn }: { nextSignsIn: boolean }) {
  markSessionEnded();
  resetAntiforgery();
  if (nextSignsIn) resetAntiforgery();
}

/** Starts `mutateAsync` and returns a reader for how it settled. */
function settle<T>(start: () => Promise<T>): () => unknown {
  let outcome: unknown = "pending";
  act(() => {
    start().then(
      (value) => {
        outcome = { resolved: value };
      },
      (error: unknown) => {
        outcome = error;
      },
    );
  });
  return () => outcome;
}

describe("useAppMutation: writes belong to the session mutate() was called in", () => {
  it.each([{ nextSignsIn: false }, { nextSignsIn: true }])(
    "a mutation function that waits and then writes sends nothing once the session has ended (next sign-in: $nextSignsIn)",
    async ({ nextSignsIn }) => {
      const sent = recordWrites();
      const gate = deferred();
      const callbacks = { onSuccess: vi.fn(), onError: vi.fn(), onSettled: vi.fn() };
      const perCall = { onSuccess: vi.fn(), onError: vi.fn(), onSettled: vi.fn() };
      const { wrapper } = providers();
      const hook = renderHook(
        () =>
          useAppMutation({
            mutationFn: async (_: undefined, { api }) => {
              await gate.promise;
              return setStatus(api);
            },
            ...callbacks,
          }),
        { wrapper },
      );

      const outcome = settle(() => hook.result.current.mutateAsync(undefined, perCall));
      await waitFor(() => {
        expect(hook.result.current.isPending).toBe(true);
      });
      endSession({ nextSignsIn });
      await act(async () => {
        gate.resolve();
        await Promise.resolve();
      });

      await waitFor(() => {
        expect(outcome()).toBeInstanceOf(SessionEndedError);
      });
      expect(sent).toEqual([]);
      for (const callback of [...Object.values(callbacks), ...Object.values(perCall)]) {
        expect(callback).not.toHaveBeenCalled();
      }
    },
  );

  it("of two writes in one mutation function, the one after the session ended is never sent", async () => {
    const sent = recordWrites();
    const between = deferred();
    const reachedGap = deferred();
    const onError = vi.fn();
    const { wrapper } = providers();
    const hook = renderHook(
      () =>
        useAppMutation({
          mutationFn: async (_: undefined, { api }) => {
            await setStatus(api);
            reachedGap.resolve();
            await between.promise;
            await setFlag(api);
          },
          onError,
        }),
      { wrapper },
    );

    const outcome = settle(() => hook.result.current.mutateAsync(undefined));
    await act(async () => {
      await reachedGap.promise;
    });
    expect(sent).toEqual([statusPath]);
    endSession({ nextSignsIn: true });
    await act(async () => {
      between.resolve();
      await Promise.resolve();
    });

    await waitFor(() => {
      expect(outcome()).toBeInstanceOf(SessionEndedError);
    });
    expect(sent).toEqual([statusPath]);
    expect(onError).not.toHaveBeenCalled();
  });

  it("an onMutate that waits may do so: the session ending meanwhile means the mutation function never runs", async () => {
    const sent = recordWrites();
    const preparing = deferred();
    const mutationFn = vi.fn(async (_: undefined, { api }: { api: ApiClient }) => {
      await setStatus(api);
    });
    const onError = vi.fn();
    const { client, wrapper } = providers();
    const hook = renderHook(
      () =>
        useAppMutation({
          mutationFn,
          onMutate: async () => {
            await client.cancelQueries();
            await preparing.promise;
          },
          onError,
        }),
      { wrapper },
    );

    const outcome = settle(() => hook.result.current.mutateAsync(undefined));
    await waitFor(() => {
      expect(hook.result.current.isPending).toBe(true);
    });
    endSession({ nextSignsIn: true });
    await act(async () => {
      preparing.resolve();
      await Promise.resolve();
    });

    await waitFor(() => {
      expect(outcome()).toBeInstanceOf(SessionEndedError);
    });
    expect(mutationFn).not.toHaveBeenCalled();
    expect(sent).toEqual([]);
    expect(onError).not.toHaveBeenCalled();
  });

  it("an onMutate that waits does not stop a write in the same session", async () => {
    const sent = recordWrites();
    const pause = deferred();
    const { client, wrapper } = providers();
    const hook = renderHook(
      () =>
        useAppMutation({
          mutationFn: async (_: undefined, { api }) => {
            await setStatus(api);
          },
          onMutate: async () => {
            await client.cancelQueries();
            await pause.promise;
          },
        }),
      { wrapper },
    );

    await act(async () => {
      const run = hook.result.current.mutateAsync(undefined);
      // onMutate is waiting now; it goes on only after this.
      pause.resolve();
      await run;
    });

    expect(sent).toEqual([statusPath]);
  });

  it("two calls started in different sessions each stay with their own", async () => {
    const sent = recordWrites();
    const gates = { first: deferred(), second: deferred() };
    const { wrapper } = providers();
    const hook = renderHook(
      () =>
        useAppMutation({
          mutationFn: async (which: "first" | "second", { api }) => {
            await gates[which].promise;
            await (which === "first" ? setStatus(api) : setFlag(api));
            return which;
          },
        }),
      { wrapper },
    );

    // The first call belongs to the session that is about to end; the second to the next one. Both are waiting at once.
    const first = settle(() => hook.result.current.mutateAsync("first"));
    endSession({ nextSignsIn: true });
    const second = settle(() => hook.result.current.mutateAsync("second"));
    // Released in the opposite order, so neither can borrow the other's session.
    await act(async () => {
      gates.second.resolve();
      await Promise.resolve();
    });
    await waitFor(() => {
      expect(second()).toEqual({ resolved: "second" });
    });
    await act(async () => {
      gates.first.resolve();
      await Promise.resolve();
    });
    await waitFor(() => {
      expect(first()).toBeInstanceOf(SessionEndedError);
    });

    expect(sent).toEqual([flagPath]);
  });

  it("in one session nothing changes: the caller's own variables everywhere, every callback, and types that need no annotation", async () => {
    const received: { ifMatch: string | null; body: unknown }[] = [];
    server.use(
      http.put("/ops/tenants/:tenantId/settings/:key", async ({ request }) => {
        received.push({ ifMatch: request.headers.get("If-Match"), body: await request.json() });
        return request.headers.get("If-Match") === '"3"'
          ? new HttpResponse(null, { status: 204, headers: { ETag: '"4"' } })
          : problemResponse(412, "precondition-failed", "The resource has changed.");
      }),
    );
    type Change = { key: string; value: string; etag: string };
    const hookCalls = { onMutate: vi.fn(), onSuccess: vi.fn(), onError: vi.fn(), onSettled: vi.fn() };
    const perCall = { onSuccess: vi.fn(), onError: vi.fn(), onSettled: vi.fn() };
    const { wrapper } = providers();
    const hook = renderHook(
      () =>
        useAppMutation({
          // Only the variables are annotated; the client, the path, its parameters and the result are inferred.
          mutationFn: async ({ key, value, etag }: Change, { api }) => {
            const { error, response } = await api.PUT("/ops/tenants/{tenantId}/settings/{key}", {
              params: { path: { tenantId, key }, header: ifMatch(etag) },
              body: { value },
            });
            if (!response.ok) throw toApiError(response, error);
            return { etag: response.headers.get("ETag") };
          },
          ...hookCalls,
        }),
      { wrapper },
    );
    expectTypeOf(hook.result.current.data).toEqualTypeOf<{ etag: string | null } | undefined>();
    expectTypeOf(hook.result.current.variables).toEqualTypeOf<Change | undefined>();
    expectTypeOf(hook.result.current.mutate).parameter(0).toEqualTypeOf<Change>();

    const saved: Change = { key: "test-setting", value: "test-value", etag: '"3"' };
    let result: unknown;
    await act(async () => {
      result = await hook.result.current.mutateAsync(saved, perCall);
    });

    expect(result).toEqual({ etag: '"4"' });
    expect(received).toEqual([{ ifMatch: '"3"', body: { value: "test-value" } }]);
    // The hook's result follows the mutation a moment later (react-query batches its updates on a timer).
    await waitFor(() => {
      expect(hook.result.current.variables).toBe(saved);
    });
    expect(hook.result.current.isSuccess).toBe(true);
    expect(hookCalls.onMutate.mock.calls[0]?.[0]).toBe(saved);
    expect(hookCalls.onSuccess.mock.calls[0]?.slice(0, 2)).toEqual([{ etag: '"4"' }, saved]);
    expect(hookCalls.onSettled.mock.calls[0]?.slice(0, 3)).toEqual([{ etag: '"4"' }, null, saved]);
    expect(perCall.onSuccess.mock.calls[0]?.slice(0, 2)).toEqual([{ etag: '"4"' }, saved]);
    expect(perCall.onSettled).toHaveBeenCalledTimes(1);
    expect(hookCalls.onError).not.toHaveBeenCalled();

    // A stale version is an ordinary refusal: the caller's onError gets the ApiError and the same variables.
    const stale: Change = { ...saved, etag: '"1"' };
    await act(async () => {
      await hook.result.current.mutateAsync(stale).catch(() => undefined);
    });
    const [error, variables] = hookCalls.onError.mock.calls[0] as [unknown, Change];
    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).status).toBe(412);
    expect(variables).toBe(stale);
    // An ordinary failure in the session is there to show.
    await waitFor(() => {
      expect(hook.result.current.isError).toBe(true);
    });
    expect(hook.result.current.error).toBe(error);
  });

  it("the handed client reads as usual, and its session is the one current at mutate()", async () => {
    server.use(http.get("/ops/tenants/:tenantId", () => HttpResponse.json({ id: tenantId })));
    const { wrapper } = providers();
    const started = currentSessionGeneration();
    const hook = renderHook(
      () =>
        useAppMutation({
          mutationFn: async (_: undefined, { api, client }) => {
            const { response } = await api.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } } });
            // TanStack Query's own context is still there.
            return { status: response.status, hasClient: typeof client.invalidateQueries === "function" };
          },
        }),
      { wrapper },
    );

    let result: unknown;
    await act(async () => {
      result = await hook.result.current.mutateAsync(undefined);
    });

    expect(result).toEqual({ status: 200, hasClient: true });
    expect(currentSessionGeneration()).toBe(started);
  });

  it.each([{ nextSignsIn: false }, { nextSignsIn: true }])(
    "mutate() with callbacks: a write after the session ended is not sent, no callback runs and no error shows (next sign-in: $nextSignsIn)",
    async ({ nextSignsIn }) => {
      const sent = recordWrites();
      const gate = deferred();
      const callbacks = { onSuccess: vi.fn(), onError: vi.fn(), onSettled: vi.fn() };
      const perCall = { onSuccess: vi.fn(), onError: vi.fn(), onSettled: vi.fn() };
      const ran = vi.fn();
      const { client, wrapper } = providers();
      const hook = renderHook(
        () =>
          useAppMutation({
            mutationFn: async (_: undefined, { api }) => {
              await gate.promise;
              ran();
              return setStatus(api);
            },
            ...callbacks,
          }),
        { wrapper },
      );

      act(() => {
        hook.result.current.mutate(undefined, perCall);
      });
      await waitFor(() => {
        expect(hook.result.current.isPending).toBe(true);
      });
      endSession({ nextSignsIn });
      await act(async () => {
        gate.resolve();
        await Promise.resolve();
      });

      await waitFor(() => {
        expect(client.getMutationCache().getAll()[0]?.state.status).toBe("error");
      });
      expect(client.getMutationCache().getAll()[0]?.state.error).toBeInstanceOf(SessionEndedError);
      expect(ran).toHaveBeenCalledTimes(1);
      expect(sent).toEqual([]);
      for (const callback of [...Object.values(callbacks), ...Object.values(perCall)]) {
        expect(callback).not.toHaveBeenCalled();
      }
      // The screen is shown no error for it: the result reads as not run.
      await waitFor(() => {
        expect(hook.result.current.isPending).toBe(false);
      });
      expect(hook.result.current.error).toBeNull();
      expect(hook.result.current.isError).toBe(false);
      expect(hook.result.current.failureReason).toBeNull();
      expect(hook.result.current.status).toBe("idle");
    },
  );

  it("a failure of its own that comes after the session ended is not shown either", async () => {
    const gate = deferred();
    const { wrapper } = providers();
    const hook = renderHook(
      () =>
        useAppMutation({
          mutationFn: async () => {
            await gate.promise;
            throw new Error("test: late failure");
          },
        }),
      { wrapper },
    );

    act(() => {
      hook.result.current.mutate();
    });
    await waitFor(() => {
      expect(hook.result.current.isPending).toBe(true);
    });
    endSession({ nextSignsIn: false });
    await act(async () => {
      gate.resolve();
      await Promise.resolve();
    });

    await waitFor(() => {
      expect(hook.result.current.isPending).toBe(false);
    });
    expect(hook.result.current.error).toBeNull();
    expect(hook.result.current.isError).toBe(false);
  });

  it.each(["succeeds", "fails"] as const)(
    "the hook's own callbacks check the run's session themselves: a late result that %s reaches none even if the query client's removal is undone",
    async (outcome) => {
      const gate = deferred();
      const callbacks = { onSuccess: vi.fn(), onError: vi.fn(), onSettled: vi.fn() };
      const { client, wrapper } = providers();
      const hook = renderHook(
        () =>
          useAppMutation({
            mutationFn: async () => {
              await gate.promise;
              if (outcome === "fails") throw new Error("test: late failure");
              return "test-late-value";
            },
            ...callbacks,
          }),
        { wrapper },
      );
      act(() => {
        hook.result.current.mutate();
      });
      await waitFor(() => {
        expect(hook.result.current.isPending).toBe(true);
      });
      // As a re-render between the query client's hook and the screen's callback would: the observer hands the mutation its
      // options again, which puts the removed callbacks back. Here the removal is simply made to do nothing.
      const mutation = client.getMutationCache().getAll()[0];
      expect(mutation).toBeDefined();
      (mutation as unknown as { setOptions: () => void }).setOptions = () => undefined;

      endSession({ nextSignsIn: true });
      await act(async () => {
        gate.resolve();
        await Promise.resolve();
      });
      // TanStack Query runs the hook's callbacks before it records the run's end, so once the status is "error" every callback that
      // was going to run has run.
      await waitFor(() => {
        expect(mutation?.state.status).toBe("error");
      });

      for (const callback of Object.values(callbacks)) {
        expect(callback).not.toHaveBeenCalled();
      }
    },
  );

  it("a read through the handed client after the session ended is refused too", async () => {
    let reads = 0;
    server.use(
      http.get("/ops/tenants/:tenantId", () => {
        reads += 1;
        return HttpResponse.json({ id: tenantId });
      }),
    );
    const gate = deferred();
    const { wrapper } = providers();
    const hook = renderHook(
      () =>
        useAppMutation({
          mutationFn: async (_: undefined, { api }) => {
            await api.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } } });
            await gate.promise;
            return api.GET("/ops/tenants/{tenantId}", { params: { path: { tenantId } } });
          },
        }),
      { wrapper },
    );

    const outcome = settle(() => hook.result.current.mutateAsync(undefined));
    await waitFor(() => {
      expect(reads).toBe(1);
    });
    endSession({ nextSignsIn: true });
    await act(async () => {
      gate.resolve();
      await Promise.resolve();
    });

    await waitFor(() => {
      expect(outcome()).toBeInstanceOf(SessionEndedError);
    });
    expect(reads).toBe(1);
  });

  it("a mutation whose session was not noted at mutate() does not run its mutation function", async () => {
    // A query client without the app's mutation cache: nothing notes the session, so there is none to bind the writes to.
    const plain = new QueryClient();
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={plain}>{children}</QueryClientProvider>;
    const mutationFn = vi.fn(() => Promise.resolve("test-value"));
    const hook = renderHook(() => useAppMutation({ mutationFn }), { wrapper });

    const outcome = settle(() => hook.result.current.mutateAsync());

    await waitFor(() => {
      expect(outcome()).toBeInstanceOf(Error);
    });
    expect((outcome() as Error).message).toBe("A mutation was started without a session.");
    expect(mutationFn).not.toHaveBeenCalled();
  });
});
