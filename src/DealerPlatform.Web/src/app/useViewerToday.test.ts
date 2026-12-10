import { act, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { useViewerToday } from "./useViewerToday";

describe("useViewerToday", () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it("returns a fixed day as it is", () => {
    const fixed = new Date(2026, 11, 10, 9, 0);
    const { result } = renderHook(() => useViewerToday(fixed));
    expect(result.current).toBe(fixed);
  });

  it("moves to the next day at local midnight and when the window regains focus", () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date(2026, 11, 10, 23, 59, 0));
    const { result } = renderHook(() => useViewerToday());
    expect(result.current.getDate()).toBe(10);
    act(() => {
      vi.advanceTimersByTime(2 * 60_000);
    });
    expect(result.current.getDate()).toBe(11);

    // A timer that slept (the computer was asleep): focus catches up.
    vi.setSystemTime(new Date(2026, 11, 13, 8, 0));
    act(() => {
      window.dispatchEvent(new Event("focus"));
    });
    expect(result.current.getDate()).toBe(13);
  });
});
