import { describe, expect, it } from "vitest";
import { clockOffset, maxClockOffsetMs } from "./useOnboarding";

describe("clockOffset", () => {
  const readAt = Date.parse("2026-12-10T15:00:00Z");

  it("Is_the_servers_Date_header_minus_the_injected_clock", () => {
    expect(clockOffset("Thu, 10 Dec 2026 15:02:00 GMT", readAt)).toBe(120_000);
    expect(clockOffset("Thu, 10 Dec 2026 14:59:00 GMT", readAt)).toBe(-60_000);
    expect(clockOffset(null, readAt)).toBe(0);
    expect(clockOffset("not a date", readAt)).toBe(0);
  });

  it("Ignores_an_offset_beyond_an_hour_either_way", () => {
    expect(maxClockOffsetMs).toBe(3_600_000);
    expect(clockOffset("Thu, 10 Dec 2026 16:00:00 GMT", readAt)).toBe(3_600_000);
    expect(clockOffset("Thu, 10 Dec 2026 16:00:01 GMT", readAt)).toBe(0);
    expect(clockOffset("Thu, 10 Dec 2026 13:59:59 GMT", readAt)).toBe(0);
  });
});
