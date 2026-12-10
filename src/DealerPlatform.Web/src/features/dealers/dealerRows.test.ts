import { describe, expect, it } from "vitest";
import { channel, tenantSummary } from "../../test/fixtures/tenants";
import { accountState, channelText, resultsAnnouncement, showingText } from "./dealerRows";

// "Today" for these tests: 10 Dec 2026 in the viewer's local time.
const today = new Date(2026, 11, 10, 9, 30);

describe("accountState", () => {
  it("gives each status its words and tone", () => {
    expect(accountState(tenantSummary({ name: "A", status: "Active" }), today)).toEqual({ text: "Active", tone: "good" });
    expect(accountState(tenantSummary({ name: "A", status: "Suspended" }), today)).toEqual({ text: "Suspended", tone: "warn" });
    expect(accountState(tenantSummary({ name: "A", status: "Closed" }), today)).toEqual({ text: "Closed", tone: "neutral" });
  });

  it("shows a running trial with its end date", () => {
    const trial = tenantSummary({ name: "A", status: "Trial", trialEndsAt: "2026-12-31T12:00:00Z" });
    expect(accountState(trial, today)).toEqual({ text: "Trial until 31 Dec 2026", tone: "info" });
  });

  it("flags a trial whose end date has passed", () => {
    const trial = tenantSummary({ name: "A", status: "Trial", trialEndsAt: "2026-12-03T12:00:00Z" });
    expect(accountState(trial, today)).toEqual({ text: "Trial ended 3 Dec 2026", tone: "warn" });
  });

  it("counts the end date itself as still running (compared by local date, not time)", () => {
    const endsToday = tenantSummary({ name: "A", status: "Trial", trialEndsAt: new Date(2026, 11, 10, 0, 5).toISOString() });
    expect(accountState(endsToday, today)).toEqual({ text: "Trial until 10 Dec 2026", tone: "info" });
    const endedYesterday = tenantSummary({ name: "A", status: "Trial", trialEndsAt: new Date(2026, 11, 9, 23, 55).toISOString() });
    expect(accountState(endedYesterday, today)).toEqual({ text: "Trial ended 9 Dec 2026", tone: "warn" });
  });

  it("shows a trial without an end date as Trial", () => {
    expect(accountState(tenantSummary({ name: "A", status: "Trial", trialEndsAt: null }), today)).toEqual({ text: "Trial", tone: "info" });
  });
});

describe("channelText", () => {
  it("says how many stores are live", () => {
    expect(channelText(channel(3, 5))).toBe("3 of 5 live");
    expect(channelText(channel(5, 5))).toBe("5 of 5 live");
    expect(channelText(channel(1, 1))).toBe("1 of 1 live");
  });

  it("says Not started when none is live, and No stores when there are none", () => {
    expect(channelText(channel(0, 4))).toBe("Not started");
    expect(channelText(channel(0, 0))).toBe("No stores");
  });
});

describe("showingText and resultsAnnouncement", () => {
  it("describes the rows shown", () => {
    expect(showingText(1, 132)).toBe("Showing 1 to 50 of 132");
    expect(showingText(3, 132)).toBe("Showing 101 to 132 of 132");
    expect(showingText(1, 1)).toBe("Showing 1 to 1 of 1");
  });

  it("announces the count, and the page when there is more than one", () => {
    expect(resultsAnnouncement(1, 132)).toBe("132 dealers, page 1 of 3");
    expect(resultsAnnouncement(2, 132)).toBe("132 dealers, page 2 of 3");
    expect(resultsAnnouncement(1, 7)).toBe("7 dealers");
    expect(resultsAnnouncement(1, 1)).toBe("1 dealer");
    expect(resultsAnnouncement(1, 0)).toBe("No dealers match");
  });
});
