import { describe, expect, it } from "vitest";
import { connection } from "../../test/fixtures/limits";
import { connectionStatus, fastPollMs, firstIncomplete, formatInstant, pollInterval, profileStatus, serverStepStatus, slowPollMs, staleAfterMs } from "./onboardingStatus";
import type { StepView } from "./types";

const now = new Date("2026-12-10T15:00:00Z");
const ago = (ms: number) => new Date(now.getTime() - ms).toISOString();

function step(overrides: Partial<StepView>): StepView {
  return {
    step: "brand",
    status: "NotStarted",
    id: null,
    providerRef: null,
    lastError: null,
    updatedAt: null,
    updatedBy: null,
    rowVersion: null,
    hasProfile: null,
    profileRowVersion: null,
    adopted: false,
    ...overrides,
  };
}
const provisioned = { definition: { manual: false }, now };
const prepared = { definition: { manual: false, preparedBy: "campaign" }, now };

describe("serverStepStatus", () => {
  it("Maps_each_server_status_to_its_words", () => {
    expect(serverStepStatus(step({}), provisioned)).toMatchObject({ state: "notStarted", words: "Not started", polls: false });
    expect(serverStepStatus(step({ status: "WaitingOnProvider" }), provisioned)).toMatchObject({ state: "waiting", words: "Waiting", polls: "slow" });
    expect(serverStepStatus(step({ status: "ActionRequired", lastError: "brand-failed:30794" }), provisioned)).toMatchObject({
      state: "needsAttention",
      words: "Needs attention",
      code: "brand-failed:30794",
      polls: false,
    });
    const failed = serverStepStatus(step({ status: "Failed" }), provisioned);
    expect(failed).toMatchObject({ state: "failed", words: "Failed" });
    expect(failed.code).toBeUndefined();
    const done = serverStepStatus(step({ status: "Done" }), provisioned);
    expect(done).toMatchObject({ state: "done", words: "Done" });
    expect(done.note).toBeUndefined();
  });

  it("In_progress_is_running_only_while_fresh_and_without_an_error", () => {
    const fresh = step({ status: "InProgress", updatedAt: ago(staleAfterMs - 1_000) });
    expect(serverStepStatus(fresh, provisioned)).toMatchObject({ state: "inProgress", polls: "fast" });
    const stale = step({ status: "InProgress", updatedAt: ago(staleAfterMs + 1_000) });
    expect(serverStepStatus(stale, provisioned)).toMatchObject({ state: "needsAttention", unfinished: true, polls: false });
    for (const code of ["provider-outcome-unknown", "provider-unavailable"]) {
      const failed = step({ status: "InProgress", lastError: code, updatedAt: ago(1_000) });
      expect(serverStepStatus(failed, provisioned)).toMatchObject({ state: "needsAttention", unfinished: true, code, polls: false });
    }
  });

  it("A_step_prepared_by_an_earlier_one_is_not_started", () => {
    // The campaign step creates the messaging service and leaves its step InProgress while the campaign waits.
    const service = step({ step: "messaging-service", status: "InProgress", updatedAt: ago(10 * 60_000) });
    const waiting = step({ step: "campaign", status: "WaitingOnProvider", updatedAt: ago(10 * 60_000 - 5) });
    expect(serverStepStatus(service, { ...prepared, preparer: waiting })).toMatchObject({ state: "notStarted", polls: false });
    // The campaign was approved later: still not run since.
    const approved = step({ step: "campaign", status: "Done", updatedAt: ago(60_000) });
    expect(serverStepStatus(service, { ...prepared, preparer: approved })).toMatchObject({ state: "notStarted" });
    // Run after the approval and cut off: did not finish.
    const cutOff = step({ step: "messaging-service", status: "InProgress", updatedAt: ago(staleAfterMs + 60_000) });
    const approvedEarlier = step({ step: "campaign", status: "Done", updatedAt: ago(staleAfterMs + 120_000) });
    expect(serverStepStatus(cutOff, { ...prepared, preparer: approvedEarlier })).toMatchObject({ state: "needsAttention", unfinished: true });
    // A step without `preparedBy` is never read as prepared: an old InProgress did not finish.
    expect(serverStepStatus(service, provisioned)).toMatchObject({ state: "needsAttention", unfinished: true });
  });

  it("A_manual_step_in_progress_is_never_polled_or_unfinished", () => {
    const manual = step({ step: "live", status: "InProgress", updatedAt: ago(staleAfterMs * 10) });
    const status = serverStepStatus(manual, { definition: { manual: true }, now });
    expect(status).toMatchObject({ state: "inProgress", polls: false });
    expect(status.unfinished).toBeUndefined();
  });

  it("A_done_step_with_an_error_carries_a_warning_or_an_info_note", () => {
    expect(serverStepStatus(step({ status: "Done", lastError: "webhook-update-failed" }), provisioned)).toMatchObject({ state: "done", note: "warn" });
    expect(serverStepStatus(step({ status: "Done", lastError: "test-send-failed:30007" }), provisioned)).toMatchObject({ state: "done", note: "warn" });
    expect(serverStepStatus(step({ status: "Done", lastError: "test-send-pending" }), provisioned)).toMatchObject({ state: "done", note: "info" });
  });
});

describe("derived statuses", () => {
  it("Business_details_are_done_once_saved", () => {
    expect(profileStatus(undefined).state).toBe("notStarted");
    expect(profileStatus(step({ step: "business-profile", hasProfile: false })).state).toBe("notStarted");
    expect(profileStatus(step({ step: "business-profile", hasProfile: true })).state).toBe("done");
  });

  it("Twilio_account_follows_the_units_connection", () => {
    const store = "00000000-0000-4000-9000-000000000001";
    expect(connectionStatus([], null).state).toBe("notStarted");
    expect(connectionStatus([connection("Sms", { status: "Disabled" })], null).state).toBe("notStarted");
    expect(connectionStatus([connection("Sms", { rooftopId: store })], null).state).toBe("notStarted");
    expect(connectionStatus([connection("Email")], null).state).toBe("notStarted");
    // The dealer's own account is not DealerDynamo's Twilio account.
    expect(connectionStatus([connection("Sms", { ownership: "Dealer" })], null).state).toBe("notStarted");
    expect(connectionStatus([connection("Sms")], null).state).toBe("done");
    expect(connectionStatus([connection("Sms", { status: "AuthFailed", lastError: "twilio-auth-failed" })], null)).toMatchObject({
      state: "needsAttention",
      code: "twilio-auth-failed",
    });
    expect(connectionStatus([connection("Sms", { status: "Draft" })], null)).toMatchObject({ state: "needsAttention", code: "connection-draft" });
  });
});

describe("polling and selection", () => {
  it("Polls_fast_while_running_slow_while_waiting_and_not_otherwise", () => {
    const of = (polls: false | "fast" | "slow") => ({ state: "done" as const, words: "Done", polls });
    expect(pollInterval([])).toBe(false);
    expect(pollInterval([of(false), of(false)])).toBe(false);
    expect(pollInterval([of("slow"), of(false)])).toBe(slowPollMs);
    expect(pollInterval([of("slow"), of("fast")])).toBe(fastPollMs);
    expect([fastPollMs, slowPollMs]).toEqual([15_000, 60_000]);
  });

  it("First_incomplete_is_the_first_step_not_done", () => {
    const s = (id: string, state: "done" | "waiting") => ({ id, status: { state, words: "", polls: false as const } });
    expect(firstIncomplete([s("a", "done"), s("b", "waiting"), s("c", "waiting")])?.id).toBe("b");
    expect(firstIncomplete([s("a", "done")])).toBeUndefined();
  });

  it("Instants_show_in_the_viewers_zone_with_the_zone_named", () => {
    // The tests run in America/New_York.
    expect(formatInstant("2026-12-10T15:04:00Z")).toBe("10 Dec 2026, 10:04 AM EST");
    expect(formatInstant("2026-07-01T03:30:00Z")).toBe("30 Jun 2026, 11:30 PM EDT");
    expect(formatInstant("not a date")).toBe("");
  });
});
