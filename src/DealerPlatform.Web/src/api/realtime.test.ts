import { afterEach, describe, expect, it, vi } from "vitest";
import { markSessionEnded } from "./queryClient";
import {
  createRealtime,
  hubUrls,
  setRealtimeDepsForTests,
  type ConnectFn,
  type HubLink,
  type RealtimeState,
  type Schedule,
} from "./realtime";

const threadId = "00000000-0000-4000-8000-0000000000e1";
const userId = "00000000-0000-4000-8000-0000000000b2";
const tenantId = "00000000-0000-4000-8000-0000000000a1";

interface Attempt {
  url: string;
  receive: (method: string, args: readonly unknown[]) => void;
  closed: () => void;
  resolve: () => void;
  reject: () => void;
  stopped: boolean;
}

/** A hand-driven connection and clock: every connect waits for the test, every retry waits for `runRetries()`. */
function rig() {
  const attempts: Attempt[] = [];
  const delays: number[] = [];
  const retries = new Set<() => void>();
  const failed: number[] = [];
  const connect: ConnectFn = (url, receive, closed) =>
    new Promise<HubLink>((resolve, reject) => {
      const attempt: Attempt = {
        url,
        receive,
        closed,
        stopped: false,
        resolve: () => {
          resolve({
            stop: () => {
              attempt.stopped = true;
              return Promise.resolve();
            },
          });
        },
        reject: () => {
          reject(new Error("The connection failed."));
        },
      };
      attempts.push(attempt);
    });
  const schedule: Schedule = (ms, run) => {
    delays.push(ms);
    retries.add(run);
    return () => {
      retries.delete(run);
    };
  };
  const runRetries = () => {
    const due = [...retries];
    retries.clear();
    for (const run of due) run();
  };
  const last = (): Attempt => {
    const attempt = attempts.at(-1);
    if (attempt === undefined) throw new Error("No attempt was made.");
    return attempt;
  };
  return {
    attempts,
    delays,
    retries,
    failed,
    runRetries,
    last,
    deps: {
      connect,
      schedule,
      onAttemptFailed: () => {
        failed.push(attempts.length);
      },
    },
  };
}

/** Lets settled promises run their callbacks. */
const flush = () => new Promise<void>((resolve) => { queueMicrotask(resolve); }).then(() => Promise.resolve());

describe("createRealtime", () => {
  afterEach(() => {
    vi.unstubAllEnvs();
  });

  it("connects to its own hub, WebSockets only, and goes from connecting to connected", async () => {
    const r = rig();
    const staff = createRealtime("staff", r.deps);
    const states: RealtimeState[] = [];
    staff.onState((s) => states.push(s));
    expect(staff.state()).toBe("stopped");
    await staff.start();
    expect(staff.state()).toBe("connecting");
    expect(r.last().url).toBe("/hubs/staff");
    r.last().resolve();
    await flush();
    expect(staff.state()).toBe("connected");
    expect(states).toEqual(["connecting", "connected"]);
    await staff.stop();
    expect(r.last().stopped).toBe(true);
    expect(staff.state()).toBe("stopped");

    const dealer = createRealtime("dealer", r.deps);
    await dealer.start();
    expect(r.last().url).toBe("/hubs/notifications");
    expect(hubUrls).toEqual({ dealer: "/hubs/notifications", staff: "/hubs/staff" });
    await dealer.stop();
  });

  it("backs off 0, 2, 5, 10, then 30 seconds without limit, and starts again from 0 after a connect", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    await realtime.start();
    for (let i = 0; i < 7; i += 1) {
      r.last().reject();
      await flush();
      expect(realtime.state()).toBe("reconnecting");
      expect(r.retries.size).toBe(1);
      r.runRetries();
    }
    expect(r.delays).toEqual([0, 2000, 5000, 10000, 30000, 30000, 30000]);
    expect(r.failed).toEqual([1, 2, 3, 4, 5, 6, 7]);
    r.last().resolve();
    await flush();
    expect(realtime.state()).toBe("connected");

    // A drop is not a failed attempt; the steps start again from 0.
    r.last().closed();
    expect(realtime.state()).toBe("reconnecting");
    r.runRetries();
    r.last().reject();
    await flush();
    expect(r.delays.slice(7)).toEqual([0, 2000]);
    expect(r.failed).toHaveLength(8);
    await realtime.stop();
    expect(r.retries.size).toBe(0);
  });

  it("A late connect never revives a stopped instance", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    const heard: unknown[] = [];
    realtime.on("message", (p) => heard.push(p));
    await realtime.start();
    const pending = r.last();
    await realtime.stop();
    pending.resolve();
    await flush();
    expect(pending.stopped).toBe(true);
    expect(realtime.state()).toBe("stopped");
    pending.receive("chat", ["message", { threadId, seq: 1 }]);
    expect(heard).toEqual([]);
    // Stop is final: starting again does nothing.
    await realtime.start();
    expect(r.attempts).toHaveLength(1);
    expect(realtime.state()).toBe("stopped");
  });

  it("a connect failing after stop schedules nothing", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    await realtime.start();
    const pending = r.last();
    await realtime.stop();
    pending.reject();
    await flush();
    expect(r.retries.size).toBe(0);
    expect(r.failed).toEqual([]);
  });

  it("stops by itself when the session ends, and drops what arrives after", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    const heard: unknown[] = [];
    realtime.on("message", (p) => heard.push(p));
    await realtime.start();
    r.last().resolve();
    await flush();
    markSessionEnded();
    r.last().receive("chat", ["message", { threadId, seq: 2 }]);
    expect(heard).toEqual([]);
    expect(realtime.state()).toBe("stopped");
    expect(r.last().stopped).toBe(true);
  });

  it("delivers valid nudges for its own hub only, as copies with the known fields", async () => {
    const r = rig();
    const dealer = createRealtime("dealer", r.deps);
    const messages: unknown[] = [];
    const presence: unknown[] = [];
    const support: unknown[] = [];
    dealer.on("message", (p) => messages.push(p));
    dealer.on("presence", (p) => presence.push(p));
    dealer.on("support", (p) => support.push(p));
    await dealer.start();
    r.last().resolve();
    await flush();
    const send = (type: unknown, payload: unknown) => {
      r.last().receive("chat", [type, payload]);
    };
    send("message", { threadId, seq: 41, extra: "ignored" });
    send("presence", { userId });
    // `support` belongs to the staff hub.
    send("support", { tenantId, seq: 3 });
    expect(messages).toEqual([{ threadId, seq: 41 }]);
    expect(presence).toEqual([{ userId }]);
    expect(support).toEqual([]);
    await dealer.stop();

    const staff = createRealtime("staff", r.deps);
    const staffMessages: unknown[] = [];
    const staffSupport: unknown[] = [];
    staff.on("message", (p) => staffMessages.push(p));
    staff.on("support", (p) => staffSupport.push(p));
    await staff.start();
    r.last().resolve();
    await flush();
    r.last().receive("chat", ["message", { threadId, seq: 1 }]);
    r.last().receive("chat", ["support", { tenantId, seq: 3 }]);
    expect(staffMessages).toEqual([]);
    expect(staffSupport).toEqual([{ tenantId, seq: 3 }]);
    await staff.stop();
  });

  it.each([
    ["no payload", ["message"]],
    ["a null payload", ["message", null]],
    ["a string payload", ["message", "text"]],
    ["a thread id that is not a GUID", ["message", { threadId: "thread-1", seq: 1 }]],
    ["a sequence of 0", ["message", { threadId, seq: 0 }]],
    ["a fractional sequence", ["message", { threadId, seq: 1.5 }]],
    ["an unsafe sequence", ["message", { threadId, seq: 2 ** 60 }]],
    ["a sequence as a string", ["message", { threadId, seq: "1" }]],
    ["a missing user id", ["presence", {}]],
    ["an unknown type", ["typing", { threadId, seq: 1 }]],
    ["a type that is not a string", [7, { threadId, seq: 1 }]],
  ])("drops a malformed nudge silently: %s", async (_, args) => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    const heard: unknown[] = [];
    realtime.on("message", (p) => heard.push(p));
    realtime.on("presence", (p) => heard.push(p));
    const log = vi.spyOn(console, "error");
    const warn = vi.spyOn(console, "warn");
    await realtime.start();
    r.last().resolve();
    await flush();
    expect(() => {
      r.last().receive("chat", args);
    }).not.toThrow();
    expect(heard).toEqual([]);
    expect(log).not.toHaveBeenCalled();
    expect(warn).not.toHaveBeenCalled();
    expect(realtime.state()).toBe("connected");
    await realtime.stop();
  });

  it("ignores notify and assigned, and a throwing handler affects no other handler", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    const heard: unknown[] = [];
    realtime.on("message", () => {
      throw new Error("A handler failed.");
    });
    realtime.on("message", (p) => heard.push(p));
    await realtime.start();
    r.last().resolve();
    await flush();
    r.last().receive("notify", ["crm.lead.created", { leadId: threadId }]);
    r.last().receive("assigned", ["crm.lead.assigned", { leadId: threadId }]);
    expect(() => {
      r.last().receive("chat", ["message", { threadId, seq: 5 }]);
    }).not.toThrow();
    expect(heard).toEqual([{ threadId, seq: 5 }]);
    expect(realtime.state()).toBe("connected");
    await realtime.stop();
  });

  it("an unsubscribed handler hears nothing more", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    const heard: unknown[] = [];
    const off = realtime.on("presence", (p) => heard.push(p));
    await realtime.start();
    r.last().resolve();
    await flush();
    off();
    r.last().receive("chat", ["presence", { userId }]);
    expect(heard).toEqual([]);
    await realtime.stop();
  });

  it("a page shown again or the network back runs a waiting retry at once, keeping the step", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    await realtime.start();
    r.last().reject();
    await flush();
    r.runRetries();
    r.last().reject();
    await flush();
    expect(r.delays).toEqual([0, 2000]);
    const visibility = vi.spyOn(document, "visibilityState", "get").mockReturnValue("visible");
    document.dispatchEvent(new Event("visibilitychange"));
    expect(r.attempts).toHaveLength(3);
    expect(r.retries.size).toBe(0);
    r.last().reject();
    await flush();
    expect(r.delays).toEqual([0, 2000, 5000]);
    window.dispatchEvent(new Event("online"));
    expect(r.attempts).toHaveLength(4);
    // Nothing waiting: shown again while connecting starts nothing more.
    document.dispatchEvent(new Event("visibilitychange"));
    expect(r.attempts).toHaveLength(4);
    // Hidden does nothing.
    r.last().reject();
    await flush();
    visibility.mockReturnValue("hidden");
    document.dispatchEvent(new Event("visibilitychange"));
    expect(r.attempts).toHaveLength(4);
    await realtime.stop();
    visibility.mockReturnValue("visible");
    document.dispatchEvent(new Event("visibilitychange"));
    window.dispatchEvent(new Event("online"));
    expect(r.attempts).toHaveLength(4);
  });

  it("the test seam refuses outside test mode", () => {
    vi.stubEnv("MODE", "production");
    expect(() => {
      setRealtimeDepsForTests(undefined);
    }).toThrow("setRealtimeDepsForTests is for tests only.");
  });
});
