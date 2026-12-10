import { renderHook } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { useSingleFlight } from "./useSingleFlight";

describe("useSingleFlight", () => {
  it("ignores a second run while the first is going, and allows one after it", async () => {
    const { result } = renderHook(() => useSingleFlight());
    let finish: () => void = () => undefined;
    let calls = 0;
    const work = () => {
      calls += 1;
      return new Promise<void>((resolve) => {
        finish = resolve;
      });
    };
    const first = result.current(work);
    const second = result.current(work);
    expect(await second).toBe(false);
    expect(calls).toBe(1);
    finish();
    expect(await first).toBe(true);
    const third = result.current(() => Promise.resolve());
    expect(await third).toBe(true);
  });

  it("allows a new run after a run that failed", async () => {
    const { result } = renderHook(() => useSingleFlight());
    await expect(result.current(() => Promise.reject(new Error("refused")))).rejects.toThrow("refused");
    expect(await result.current(() => Promise.resolve())).toBe(true);
  });
});
