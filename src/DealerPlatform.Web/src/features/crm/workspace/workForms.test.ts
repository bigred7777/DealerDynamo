import { describe, expect, it } from "vitest";
import { checkAppointment, checkLog, checkOutcome, checkTask } from "./workForms";

const now = new Date("2026-12-18T15:00:00Z");
const eastern = "America/New_York";
const log = { kind: "Call" as const, direction: "Outbound" as const, outcome: "", minutes: "", body: "", when: "now" as const, day: "", time: "" };

describe("checkLog", () => {
  it("just_now_sends_no_time_and_minutes_become_seconds", () => {
    expect(checkLog({ ...log, minutes: "3", outcome: " Booked " }, now, eastern)).toEqual({
      ok: true,
      value: { direction: "Outbound", outcome: "Booked", durationSeconds: 180, body: undefined, occurredAt: undefined },
    });
  });

  it("earlier_is_on_the_store_s_clock_and_never_in_the_future", () => {
    expect(checkLog({ ...log, when: "earlier", day: "2026-12-18", time: "09:30" }, now, eastern)).toMatchObject({ ok: true, value: { occurredAt: "2026-12-18T14:30:00.000Z" } });
    expect(checkLog({ ...log, when: "earlier", day: "2026-12-18", time: "10:00" }, now, eastern).ok).toBe(true);
    expect(checkLog({ ...log, when: "earlier", day: "2026-12-18", time: "10:01" }, now, eastern)).toEqual({ ok: false, errors: { time: "That time has not come yet. Enter when it happened." } });
  });

  it("a_visit_or_note_has_no_direction_and_a_note_needs_text", () => {
    expect(checkLog({ ...log, kind: "Visit" }, now, eastern)).toMatchObject({ ok: true, value: { direction: undefined } });
    expect(checkLog({ ...log, kind: "Note", body: "  " }, now, eastern)).toEqual({ ok: false, errors: { body: "Type the note." } });
  });

  it("minutes_are_whole_and_at_most_a_day", () => {
    expect(checkLog({ ...log, minutes: "1440" }, now, eastern).ok).toBe(true);
    expect(checkLog({ ...log, minutes: "1441" }, now, eastern).ok).toBe(false);
    expect(checkLog({ ...log, minutes: "-1" }, now, eastern).ok).toBe(false);
  });
});

describe("checkTask", () => {
  it("due_on_the_store_s_clock_today_or_later", () => {
    expect(checkTask({ title: " Call ", day: "2026-12-18", time: "17:00" }, "2026-12-18", eastern)).toEqual({ ok: true, value: { title: "Call", dueAt: "2026-12-18T22:00:00.000Z" } });
    expect(checkTask({ title: "Call", day: "2026-12-17", time: "17:00" }, "2026-12-18", eastern)).toEqual({ ok: false, errors: { day: "Pick today or a later day." } });
  });

  it("outcome_at_most_200", () => {
    expect(checkOutcome("  ")).toEqual({ ok: true, value: undefined });
    expect(checkOutcome("O".repeat(201)).ok).toBe(false);
  });
});

describe("checkAppointment", () => {
  it("an_untouched_day_and_time_keep_the_original_start", () => {
    // The second 1:30 AM on 1 Nov 2026 Eastern (06:30 UTC): built again from its day and time it would be the first (05:30 UTC).
    const original = { day: "2026-11-01", time: "01:30", start: "2026-11-01T06:30:00.000Z" };
    expect(checkAppointment({ day: "2026-11-01", time: "01:30", length: 90, notes: "" }, now, eastern, original)).toEqual({
      ok: true,
      value: { start: "2026-11-01T06:30:00.000Z", end: "2026-11-01T08:00:00.000Z", notes: "" },
    });
  });

  it("a_start_chosen_here_must_not_have_passed", () => {
    expect(checkAppointment({ day: "2026-12-18", time: "09:00", length: 60, notes: "" }, now, eastern, undefined)).toEqual({ ok: false, errors: { time: "Pick a time that has not passed." } });
    expect(checkAppointment({ day: "2026-12-18", time: "11:00", length: 60, notes: "" }, now, eastern, undefined)).toMatchObject({ ok: true, value: { start: "2026-12-18T16:00:00.000Z", end: "2026-12-18T17:00:00.000Z" } });
  });
});
