import { QueryClientProvider, useMutation } from "@tanstack/react-query";
import { act, renderHook, waitFor } from "@testing-library/react";
import type { ReactNode } from "react";
import { describe, expect, it, vi } from "vitest";
import { createQueryClient, isSessionEnded, markSessionEnded, SessionEndedError } from "./queryClient";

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

describe("late mutation results", () => {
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
    // onError and onSettled still run (with the SessionEndedError), so a screen can tell and ignore it.
    expect(t.onError).toHaveBeenCalledTimes(1);
    expect(t.onSettled).toHaveBeenCalledTimes(1);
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
