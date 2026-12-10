// This file tests the query client's own guard, which covers a plain useMutation too.
// eslint-disable-next-line no-restricted-imports
import { QueryClientProvider, useMutation } from "@tanstack/react-query";
import { act, renderHook, waitFor } from "@testing-library/react";
import type { ReactNode } from "react";
import { describe, expect, expectTypeOf, it, vi } from "vitest";
import { createQueryClient, isSessionEnded, markSessionEnded, SessionEndedError } from "./queryClient";
import { useAppMutation } from "./useAppMutation";

function setup() {
  const client = createQueryClient({ retryDelay: 0 });
  // Made up front: the mutation function is called a little after mutate(), and the test may answer before that.
  let resolve: (value: string) => void = () => undefined;
  const promise = new Promise<string>((done) => {
    resolve = done;
  });
  const onSuccess = vi.fn((data: string) => {
    client.setQueryData(["saved"], data);
  });
  const onSettled = vi.fn();
  const onError = vi.fn();
  const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  const hook = renderHook(
    () =>
      useMutation({
        mutationFn: () => promise,
        onSuccess,
        onSettled,
        onError,
      }),
    { wrapper },
  );
  return { client, hook, onSuccess, onSettled, onError, finish: (value: string) => {
      resolve(value);
    },
  };
}

describe("late mutation results (the query client's own guard, for any useMutation)", () => {
  it("a mutation that finishes in the same session runs its callbacks as usual", async () => {
    const t = setup();
    act(() => {
      t.hook.result.current.mutate();
    });
    await act(async () => {
      t.finish("test-value");
      await Promise.resolve();
    });
    await waitFor(() => {
      expect(t.hook.result.current.isSuccess).toBe(true);
    });
    expect(t.onSuccess).toHaveBeenCalledTimes(1);
    expect(t.client.getQueryData(["saved"])).toBe("test-value");
  });

  it("a mutation still in flight when the session ends writes nothing and fails with SessionEndedError", async () => {
    const t = setup();
    act(() => {
      t.hook.result.current.mutate();
    });
    markSessionEnded();
    await act(async () => {
      t.finish("test-late-value");
      await Promise.resolve();
    });
    await waitFor(() => {
      expect(t.hook.result.current.isError).toBe(true);
    });
    expect(t.onSuccess).not.toHaveBeenCalled();
    expect(t.client.getQueryData(["saved"])).toBeUndefined();
    expect(t.hook.result.current.data).toBeUndefined();
    const error: unknown = t.hook.result.current.error;
    expect(error).toBeInstanceOf(SessionEndedError);
    expect(isSessionEnded(error)).toBe(true);
    expect(isSessionEnded(new Error("test"))).toBe(false);
    // The error says nothing about the data or the person.
    expect(error).toHaveProperty("message", "The session ended before the change was confirmed.");
    // No screen callback hears of it.
    expect(t.onError).not.toHaveBeenCalled();
    expect(t.onSettled).not.toHaveBeenCalled();
  });

  it("a mutation that fails after the session ended calls neither onError nor onSettled", async () => {
    const client = createQueryClient({ retryDelay: 0 });
    const onError = vi.fn();
    const onSettled = vi.fn();
    let fail: (error: unknown) => void = () => undefined;
    const promise = new Promise<string>((_resolve, reject) => {
      fail = reject;
    });
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
    const hook = renderHook(() => useMutation({ mutationFn: () => promise, onError, onSettled }), { wrapper });
    act(() => {
      hook.result.current.mutate();
    });
    markSessionEnded();
    await act(async () => {
      fail(new Error("test: late failure"));
      await Promise.resolve();
    });
    await waitFor(() => {
      expect(hook.result.current.isError).toBe(true);
    });
    expect(onError).not.toHaveBeenCalled();
    expect(onSettled).not.toHaveBeenCalled();
  });

  it("a mutation started after the session ended is not affected", async () => {
    markSessionEnded();
    const t = setup();
    act(() => {
      t.hook.result.current.mutate();
    });
    await act(async () => {
      t.finish("test-new-value");
      await Promise.resolve();
    });
    await waitFor(() => {
      expect(t.hook.result.current.isSuccess).toBe(true);
    });
    expect(t.client.getQueryData(["saved"])).toBe("test-new-value");
  });
});

describe("useAppMutation", () => {
  it("mutateAsync rejects with SessionEndedError when the answer, success or failure, comes after the session ended", async () => {
    const client = createQueryClient({ retryDelay: 0 });
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
    let finish: { resolve: (value: string) => void; reject: (error: unknown) => void } = { resolve: () => undefined, reject: () => undefined };
    const hook = renderHook(
      () =>
        useAppMutation({
          mutationFn: () =>
            new Promise<string>((resolve, reject) => {
              finish = { resolve, reject };
            }),
        }),
      { wrapper },
    );
    for (const outcome of ["resolve", "reject"] as const) {
      let settled: unknown;
      act(() => {
        hook.result.current.mutateAsync().then(
          () => {
            settled = "resolved";
          },
          (error: unknown) => {
            settled = error;
          },
        );
      });
      await waitFor(() => {
        expect(hook.result.current.isPending).toBe(true);
      });
      markSessionEnded();
      await act(async () => {
        if (outcome === "resolve") finish.resolve("test-late");
        else finish.reject(new Error("test: late failure"));
        await Promise.resolve();
      });
      await waitFor(() => {
        expect(settled).toBeInstanceOf(SessionEndedError);
      });
    }
  });
});

describe("mutation defaults", () => {
  it("mutations never retry and never wait for the network (so none is sent later under another session)", () => {
    const defaults = createQueryClient().getDefaultOptions().mutations;
    expect(defaults?.retry).toBe(false);
    expect(defaults?.networkMode).toBe("always");
  });

  it("useAppMutation does not take retry, scope, throwOnError or networkMode", () => {
    type Options = Parameters<typeof useAppMutation>[0];
    expectTypeOf<Options>().not.toHaveProperty("retry");
    expectTypeOf<Options>().not.toHaveProperty("scope");
    expectTypeOf<Options>().not.toHaveProperty("throwOnError");
    expectTypeOf<Options>().not.toHaveProperty("networkMode");
    expectTypeOf<Options>().toHaveProperty("mutationFn");
  });
});
