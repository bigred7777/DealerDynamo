import type { QueryKey } from "@tanstack/react-query";
import { describe, expect, it } from "vitest";
import { createLiveQueue, liveDebounceMs, liveImmediateGapMs, liveMaxWaitMs, type LiveSchedule, type RefetchType } from "./crmLiveQueue";

/** A clock run by hand: timers fire only when the test moves time on. */
function rig() {
  let now = 0;
  const timers = new Set<{ at: number; run: () => void }>();
  const schedule: LiveSchedule = (ms, run) => {
    const timer = { at: now + ms, run };
    timers.add(timer);
    return () => {
      timers.delete(timer);
    };
  };
  const reads: { key: string; refetchType: RefetchType; at: number }[] = [];
  const queue = createLiveQueue((key: QueryKey, refetchType) => {
    reads.push({ key: JSON.stringify(key), refetchType, at: now });
  }, schedule);
  const tick = (ms: number) => {
    const end = now + ms;
    for (;;) {
      const next = [...timers].filter((t) => t.at <= end).sort((a, b) => a.at - b.at)[0];
      if (next === undefined) break;
      timers.delete(next);
      now = next.at;
      next.run();
    }
    now = end;
  };
  return { queue, reads, tick, pending: () => timers.size };
}

const myDay = ["crm", "myDay", "s1"] as const;
const leads = ["crm", "leads", "s1"] as const;

describe("crmLiveQueue", () => {
  it("A_burst_within_the_pause_reads_once_after_the_last_push", () => {
    const r = rig();
    r.queue.add([myDay]);
    r.tick(3000);
    r.queue.add([myDay, leads]);
    r.tick(liveDebounceMs - 1);
    expect(r.reads).toEqual([]);
    r.tick(1);
    expect(r.reads).toEqual([
      { key: JSON.stringify(myDay), refetchType: "active", at: 8000 },
      { key: JSON.stringify(leads), refetchType: "active", at: 8000 },
    ]);
    expect(r.pending()).toBe(0);
  });

  it("A_steady_stream_reads_at_15_seconds_at_most", () => {
    const r = rig();
    for (let t = 0; t < 40_000; t += 2000) {
      r.queue.add([myDay]);
      r.tick(2000);
    }
    // Every push is 2 seconds after the last, so the pause never ends: the deadline reads instead, 15 seconds after the first push of
    // each batch (the second batch starts with the push at 16 seconds).
    expect(r.reads.map((read) => read.at)).toEqual([liveMaxWaitMs, 16_000 + liveMaxWaitMs]);
  });

  it("An_urgent_push_reads_at_once_and_takes_what_waits_with_it", () => {
    const r = rig();
    r.queue.add([leads]);
    r.tick(1000);
    r.queue.urgent([myDay]);
    expect(r.reads.map((read) => [read.key, read.at])).toEqual([
      [JSON.stringify(leads), 1000],
      [JSON.stringify(myDay), 1000],
    ]);
    // Nothing left waiting: no second read later.
    r.tick(liveMaxWaitMs);
    expect(r.reads).toHaveLength(2);
  });

  it("Urgent_pushes_read_at_once_only_once_in_5_seconds", () => {
    const r = rig();
    r.queue.urgent([myDay]);
    r.tick(1000);
    r.queue.urgent([myDay]);
    r.tick(1000);
    r.queue.urgent([myDay]);
    expect(r.reads.map((read) => read.at)).toEqual([0]);
    // The two inside the gap wait as any push does: 5 seconds after the last.
    r.tick(liveDebounceMs);
    expect(r.reads.map((read) => read.at)).toEqual([0, 2000 + liveDebounceMs]);
    // The gap is over: the next urgent push reads at once again.
    r.tick(liveImmediateGapMs);
    r.queue.urgent([myDay]);
    expect(r.reads).toHaveLength(3);
  });

  it("Dispose_marks_what_waits_stale_without_reading_and_hears_nothing_more", () => {
    const r = rig();
    r.queue.add([myDay]);
    r.queue.dispose();
    expect(r.reads).toEqual([{ key: JSON.stringify(myDay), refetchType: "none", at: 0 }]);
    expect(r.pending()).toBe(0);
    r.queue.add([leads]);
    r.queue.urgent([leads]);
    r.tick(liveMaxWaitMs);
    expect(r.reads).toHaveLength(1);
  });

  it("An_empty_push_starts_no_timer", () => {
    const r = rig();
    r.queue.add([]);
    expect(r.pending()).toBe(0);
  });
});
