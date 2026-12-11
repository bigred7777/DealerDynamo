import { describe, expect, it } from "vitest";
import { tenantSummary } from "../test/fixtures/tenants";
import { accountState } from "./accountState";

// "Today" for these tests: 10 Dec 2026 in the viewer's local time.
const today = new Date(2026, 11, 10, 9, 30);

describe("accountState", () => {
  it("gives each status its words and tone", () => {
    expect(accountState(tenantSummary({ name: "A", status: "Active" }), today)).toEqual({ text: "Active", tone: "good" });
    expect(accountState(tenantSummary({ name: "A", status: "Suspended" }), today)).toEqual({ text: "Suspended", tone: "warn" });
    expect(accountState(tenantSummary({ name: "A", status: "Closed" }), today)).toEqual({ text: "Closed", tone: "neutral" });
  });

  it("shows a running trial with its end date", () => {
    const trial = tenantSummary({ name: "A", status: "Trial", trialEndsAt: "2026-12-31T23:59:59Z" });
    expect(accountState(trial, today)).toEqual({ text: "Trial until 31 Dec 2026", tone: "info" });
  });

  it("flags a trial whose end date has passed", () => {
    const trial = tenantSummary({ name: "A", status: "Trial", trialEndsAt: "2026-12-03T23:59:59Z" });
    expect(accountState(trial, today)).toEqual({ text: "Trial ended 3 Dec 2026", tone: "warn" });
  });

  it("counts the end day itself as still running, and the day after as ended", () => {
    const endsToday = tenantSummary({ name: "A", status: "Trial", trialEndsAt: "2026-12-10T23:59:59Z" });
    expect(accountState(endsToday, today)).toEqual({ text: "Trial until 10 Dec 2026", tone: "info" });
    const endedYesterday = tenantSummary({ name: "A", status: "Trial", trialEndsAt: "2026-12-09T23:59:59Z" });
    expect(accountState(endedYesterday, today)).toEqual({ text: "Trial ended 9 Dec 2026", tone: "warn" });
  });

  it("reads the end as its UTC calendar day, even where the viewer's local date of that instant is earlier", () => {
    // Older data carried as midnight UTC: 10 Dec 00:00 UTC is still 9 Dec in New York (the pinned test zone), but the trial ends on
    // 10 Dec all the same (the current convention carries the day as 23:59:59 UTC).
    const midnight = tenantSummary({ name: "A", status: "Trial", trialEndsAt: "2026-12-10T00:00:00Z" });
    expect(accountState(midnight, today).text).toBe("Trial until 10 Dec 2026");
    // Other older data: its UTC calendar day (10 Dec), not New York's (9 Dec, 21:00).
    const older = tenantSummary({ name: "A", status: "Trial", trialEndsAt: "2026-12-10T02:00:00Z" });
    expect(accountState(older, today).text).toBe("Trial until 10 Dec 2026");
    expect(accountState(older, new Date(2026, 11, 11, 0, 1))).toEqual({ text: "Trial ended 10 Dec 2026", tone: "warn" });
  });

  it("shows a trial without an end date as Trial", () => {
    expect(accountState(tenantSummary({ name: "A", status: "Trial", trialEndsAt: null }), today)).toEqual({ text: "Trial", tone: "info" });
  });
});
