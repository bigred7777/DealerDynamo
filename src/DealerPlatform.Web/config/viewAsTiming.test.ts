// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { sessionLifetimeMs, sessionMaximumMs } from "../src/features/viewas/timing";

/**
 * The view as the dealer works out a new session's 8-hour cap from its end (the start answer carries no start), so its two
 * timings must be the server's (`ImpersonationSessions.DefaultLifetime` and `MaxLifetime`).
 */
const source = readFileSync(new URL("../../DealerPlatform.Api/Auth/ImpersonationSessions.cs", import.meta.url), "utf8");

describe("view as dealer timing", () => {
  it("Session_timings_match_the_server", () => {
    const lifetime = /DefaultLifetime = TimeSpan\.FromMinutes\((\d+)\)/.exec(source)?.[1];
    const maximum = /MaxLifetime = TimeSpan\.FromHours\((\d+)\)/.exec(source)?.[1];
    expect(Number(lifetime) * 60_000).toBe(sessionLifetimeMs);
    expect(Number(maximum) * 3_600_000).toBe(sessionMaximumMs);
  });
});
