import { afterEach, describe, expect, it, vi } from "vitest";
import { markSessionEnded } from "./queryClient";
import {
  createRealtime,
  hubUrls,
  setRealtimeDepsForTests,
  type ConnectFn,
  type CrmNudge,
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
  signal: AbortSignal;
  resolve: () => void;
  reject: () => void;
  stopped: boolean;
}

/** A hand-driven connection and clock: every connect waits for the test, every retry waits for `runRetries()`. */
function rig() {
  const attempts: Attempt[] = [];
  const delays: number[] = [];
  const retries = new Set<() => void>();
  const timeouts: { ms: number; run: () => void }[] = [];
  const steadies: { ms: number; run: () => void }[] = [];
  const failed: number[] = [];
  const connect: ConnectFn = (url, receive, closed, signal) =>
    new Promise<HubLink>((resolve, reject) => {
      const attempt: Attempt = {
        url,
        receive,
        closed,
        signal,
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
  const schedule: Schedule = (ms, run, purpose) => {
    if (purpose !== "retry") {
      const list = purpose === "steady" ? steadies : timeouts;
      const entry = { ms, run };
      list.push(entry);
      return () => {
        const index = list.indexOf(entry);
        if (index >= 0) list.splice(index, 1);
      };
    }
    delays.push(ms);
    retries.add(run);
    return () => {
      retries.delete(run);
    };
  };
  const runAll = (list: { run: () => void }[]) => {
    for (const entry of list.splice(0)) entry.run();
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
    timeouts,
    steadies,
    failed,
    runRetries,
    runTimeouts: () => {
      runAll(timeouts);
    },
    runSteady: () => {
      runAll(steadies);
    },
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

    // Connected long enough: a drop is not a failed attempt, and the steps start again from 0.
    r.runSteady();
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

  it("A_close_reported_for_a_stop_changes_nothing", async () => {
    // SignalR calls onclose when a connection is stopped too, not only when it is lost: after stop() that close is no loss.
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    const states: RealtimeState[] = [];
    realtime.onState((s) => states.push(s));
    await realtime.start();
    r.last().resolve();
    await flush();
    const link = r.last();
    await realtime.stop();
    expect(link.stopped).toBe(true);
    link.closed();
    await flush();
    expect(realtime.state()).toBe("stopped");
    expect(r.retries.size).toBe(0);
    expect(r.failed).toEqual([]);
    expect(r.attempts).toHaveLength(1);

    // A link stopped because its connect was answered after the attempt was given up: its close is no loss either.
    const second = createRealtime("dealer", r.deps);
    await second.start();
    const late = r.last();
    r.runTimeouts();
    expect(r.failed).toEqual([2]);
    late.resolve();
    await flush();
    expect(late.stopped).toBe(true);
    late.closed();
    await flush();
    expect(r.failed).toEqual([2]);
    expect(r.retries.size).toBe(1);
    await second.stop();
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

  it("The_back_off_resets_only_after_thirty_seconds_connected", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    await realtime.start();
    r.last().reject();
    await flush();
    r.runRetries();
    r.last().reject();
    await flush();
    r.runRetries();
    // Connected, then closed before 30 seconds: a failed attempt, the step goes on, the session is checked.
    r.last().resolve();
    await flush();
    expect(realtime.state()).toBe("connected");
    expect(r.steadies.map((t) => t.ms)).toEqual([30_000]);
    r.last().closed();
    expect(r.steadies).toEqual([]);
    expect(realtime.state()).toBe("reconnecting");
    expect(r.delays).toEqual([0, 2000, 5000]);
    expect(r.failed).toHaveLength(3);
    r.runRetries();
    // Connected for 30 seconds, then closed: a drop, the steps start again from 0, no session check.
    r.last().resolve();
    await flush();
    r.runSteady();
    r.last().closed();
    expect(r.delays).toEqual([0, 2000, 5000, 0]);
    expect(r.failed).toHaveLength(3);
    // And the next quick close goes on from there.
    r.runRetries();
    r.last().resolve();
    await flush();
    r.last().closed();
    expect(r.delays).toEqual([0, 2000, 5000, 0, 2000]);
    expect(r.failed).toHaveLength(4);
    await realtime.stop();
    expect(r.steadies).toEqual([]);
  });

  it("gives up an attempt unanswered after 20 seconds, and stops what it brings later", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    await realtime.start();
    const hung = r.last();
    expect(r.timeouts.map((t) => t.ms)).toEqual([20_000]);
    r.runTimeouts();
    expect(hung.signal.aborted).toBe(true);
    expect(realtime.state()).toBe("reconnecting");
    expect(r.failed).toEqual([1]);
    expect(r.delays).toEqual([0]);
    r.runRetries();
    expect(r.attempts).toHaveLength(2);
    hung.resolve();
    await flush();
    expect(hung.stopped).toBe(true);
    expect(realtime.state()).toBe("reconnecting");
    r.last().resolve();
    await flush();
    expect(realtime.state()).toBe("connected");
    // An answered attempt's timeout is cancelled.
    expect(r.timeouts).toEqual([]);
    await realtime.stop();
  });

  it("works with a schedule that runs at once", async () => {
    let failuresLeft = 3;
    const attempts: string[] = [];
    const connect: ConnectFn = (url) => {
      attempts.push(url);
      if (failuresLeft > 0) {
        failuresLeft -= 1;
        return Promise.reject(new Error("The connection failed."));
      }
      return Promise.resolve({ stop: () => Promise.resolve() });
    };
    const schedule: Schedule = (_ms, run, purpose) => {
      if (purpose === "retry") run();
      return () => undefined;
    };
    const realtime = createRealtime("dealer", { connect, schedule });
    await realtime.start();
    for (let i = 0; i < 10; i += 1) await flush();
    expect(attempts).toHaveLength(4);
    expect(realtime.state()).toBe("connected");
    // Nothing is waiting, so a page shown again starts nothing.
    document.dispatchEvent(new Event("visibilitychange"));
    expect(attempts).toHaveLength(4);
    await realtime.stop();
  });

  it("a close before the connect is answered counts as a failed attempt, never connected", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    const states: RealtimeState[] = [];
    realtime.onState((s) => states.push(s));
    await realtime.start();
    const early = r.last();
    early.closed();
    early.resolve();
    await flush();
    expect(early.stopped).toBe(true);
    expect(states).toEqual(["connecting", "reconnecting"]);
    expect(r.failed).toEqual([1]);
    expect(r.delays).toEqual([0]);
    await realtime.stop();
  });

  it("stop tells a connect in flight to give up", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    await realtime.start();
    expect(r.last().signal.aborted).toBe(false);
    await realtime.stop();
    expect(r.last().signal.aborted).toBe(true);
  });

  it("a connect answered after the session ended is stopped, and so is the instance", async () => {
    const r = rig();
    const realtime = createRealtime("dealer", r.deps);
    await realtime.start();
    markSessionEnded();
    r.last().resolve();
    await flush();
    expect(r.last().stopped).toBe(true);
    expect(realtime.state()).toBe("stopped");
  });

  describe("CRM nudges", () => {
    const rooftopId = "00000000-0000-4000-8000-0000000000c1";
    const leadId = "00000000-0000-4000-8000-0000000000f1";
    const customerId = "00000000-0000-4000-8000-0000000000f2";
    const messageId = "00000000-0000-4000-8000-0000000000f3";

    async function connected(kind: "dealer" | "staff" = "dealer") {
      const r = rig();
      const realtime = createRealtime(kind, r.deps);
      const heard: CrmNudge[] = [];
      realtime.onCrm((nudge) => heard.push(nudge));
      await realtime.start();
      r.last().resolve();
      await flush();
      return { r, realtime, heard };
    }

    it("dispatches notify and assigned CRM nudges with ids only", async () => {
      const { r, realtime, heard } = await connected();
      r.last().receive("notify", ["crm.lead.created", { leadId, customerId, rooftopId, formSubmissionId: null, customerName: "Jordan Sample" }]);
      r.last().receive("assigned", [
        "crm.message.received",
        { messageId, customerId, rooftopId, assignedUserId: userId, body: "Is the car still there?", phone: "+15550100123" },
      ]);
      r.last().receive("assigned", ["crm.lead.assigned", { leadId, customerId, rooftopId, assignedUserId: userId, actorUserId: userId }]);
      expect(heard).toEqual([
        { type: "crm.lead.created", personal: false, rooftopId, leadId, customerId },
        { type: "crm.message.received", personal: true, rooftopId, customerId, messageId, assignedUserId: userId },
        { type: "crm.lead.assigned", personal: true, rooftopId, leadId, customerId, actorUserId: userId, assignedUserId: userId },
      ]);
      await realtime.stop();
    });

    it.each([
      ["an unknown type", ["crm.lead.received", { leadId, rooftopId }]],
      ["a type the screens do not use", ["crm.revocation.flagged", { customerId, rooftopId }]],
      ["a showroom event with no store", ["crm.showroom.visit_started", { visitId: messageId }]],
      ["a type that is not a string", [7, { leadId, rooftopId }]],
      ["no payload", ["crm.lead.created"]],
      ["a missing store", ["crm.lead.created", { leadId }]],
      ["a store that is not a GUID", ["crm.lead.created", { leadId, rooftopId: "Harbor Motors" }]],
      ["a store that is a number", ["crm.lead.created", { leadId, rooftopId: 7 }]],
    ])("drops a malformed CRM nudge silently: %s", async (_, args) => {
      const log = vi.spyOn(console, "error");
      const warn = vi.spyOn(console, "warn");
      const info = vi.spyOn(console, "log");
      const { r, realtime, heard } = await connected();
      expect(() => {
        r.last().receive("notify", args);
        r.last().receive("assigned", args);
      }).not.toThrow();
      expect(heard).toEqual([]);
      for (const spy of [log, warn, info]) expect(spy).not.toHaveBeenCalled();
      expect(realtime.state()).toBe("connected");
      await realtime.stop();
    });

    it("copies only the ids that are GUIDs", async () => {
      const { r, realtime, heard } = await connected();
      r.last().receive("notify", ["crm.lead.assigned", { leadId: "lead-1", customerId: 42, rooftopId, actorUserId: "Dana Example" }]);
      expect(heard).toEqual([{ type: "crm.lead.assigned", personal: false, rooftopId }]);
      await realtime.stop();
    });

    it("accepts the three showroom events with their ids only", async () => {
      const { r, realtime, heard } = await connected();
      const visitId = messageId;
      const salespersonId = userId;
      const actorUserId = leadId;
      r.last().receive("notify", ["crm.upqueue.changed", { rooftopId, displayName: "Riley Example" }]);
      r.last().receive("assigned", ["crm.showroom.visit_started", { visitId, rooftopId, salespersonId, actorUserId, customerName: "Jordan Sample", phone: "+15550100123" }]);
      r.last().receive("notify", ["crm.showroom.visit_ended", { visitId, rooftopId, salespersonId, outcome: "Sold" }]);
      r.last().receive("notify", ["crm.showroom.visit_started", { visitId: "visit-1", rooftopId, salespersonId: "Riley Example" }]);
      expect(heard).toEqual([
        { type: "crm.upqueue.changed", personal: false, rooftopId },
        { type: "crm.showroom.visit_started", personal: true, rooftopId, visitId, salespersonId, actorUserId },
        { type: "crm.showroom.visit_ended", personal: false, rooftopId, visitId, salespersonId },
        { type: "crm.showroom.visit_started", personal: false, rooftopId },
      ]);
      await realtime.stop();
    });

    it("accepts a call for a visit's salesperson and both sides of a handover, with their ids only", async () => {
      const { r, realtime, heard } = await connected();
      const [visitId, salespersonId, actorUserId, fromUserId, toUserId] = [messageId, userId, leadId, customerId, userId];
      const called = { visitId, rooftopId, salespersonId, actorUserId };
      const handed = { visitId, rooftopId, fromUserId, toUserId, actorUserId };
      r.last().receive("assigned", ["crm.showroom.visit_called", { ...called, customerName: "Jordan Sample" }]);
      r.last().receive("notify", ["crm.showroom.visit_handed_over", { ...handed, note: "Jordan Sample" }]);
      r.last().receive("assigned", ["crm.showroom.visit_handed_over", handed]);
      r.last().receive("handedOver", ["crm.showroom.visit_handed_over", { visitId, rooftopId, toUserId, customerName: "Jordan Sample" }]);
      expect(heard).toEqual([
        { type: "crm.showroom.visit_called", personal: true, ...called },
        { type: "crm.showroom.visit_handed_over", personal: false, ...handed },
        { type: "crm.showroom.visit_handed_over", personal: true, ...handed },
        { type: "crm.showroom.visit_handed_over", personal: true, handedAway: true, visitId, rooftopId, toUserId },
      ]);
      await realtime.stop();
    });

    it("takes nothing but a handover from handedOver", async () => {
      const { r, realtime, heard } = await connected();
      r.last().receive("handedOver", ["crm.showroom.visit_started", { visitId: messageId, rooftopId, salespersonId: userId }]);
      r.last().receive("handedOver", ["crm.lead.assigned", { leadId, rooftopId, assignedUserId: userId }]);
      expect(heard).toEqual([]);
      await realtime.stop();
    });

    it("a staff connection drops notify and assigned", async () => {
      const { r, realtime, heard } = await connected("staff");
      r.last().receive("notify", ["crm.lead.created", { leadId, rooftopId }]);
      r.last().receive("assigned", ["crm.lead.assigned", { leadId, rooftopId }]);
      r.last().receive("handedOver", ["crm.showroom.visit_handed_over", { visitId: messageId, rooftopId, toUserId: userId }]);
      expect(heard).toEqual([]);
      await realtime.stop();
    });

    it("a CRM handler that throws does not stop the others, and chat nudges are unchanged", async () => {
      const { r, realtime, heard } = await connected();
      realtime.onCrm(() => {
        throw new Error("A handler failed.");
      });
      const later: CrmNudge[] = [];
      realtime.onCrm((nudge) => later.push(nudge));
      const chat: unknown[] = [];
      realtime.on("message", (p) => chat.push(p));
      expect(() => {
        r.last().receive("notify", ["crm.appointment.changed", { appointmentId: messageId, rooftopId }]);
      }).not.toThrow();
      r.last().receive("chat", ["message", { threadId, seq: 9 }]);
      expect(heard).toHaveLength(1);
      expect(later).toHaveLength(1);
      expect(chat).toEqual([{ threadId, seq: 9 }]);
      await realtime.stop();
    });

    it("an unsubscribed CRM handler and a stopped instance hear nothing more", async () => {
      const { r, realtime, heard } = await connected();
      const later: CrmNudge[] = [];
      const off = realtime.onCrm((nudge) => later.push(nudge));
      off();
      r.last().receive("notify", ["crm.lead.created", { leadId, rooftopId }]);
      expect(later).toEqual([]);
      expect(heard).toHaveLength(1);
      const link = r.last();
      await realtime.stop();
      link.receive("notify", ["crm.lead.created", { leadId, rooftopId }]);
      expect(heard).toHaveLength(1);
      const late = realtime.onCrm(() => undefined);
      expect(late).toBeTypeOf("function");
      late();
    });
  });

  it("the test seam refuses outside test mode", () => {
    vi.stubEnv("MODE", "production");
    expect(() => {
      setRealtimeDepsForTests(undefined);
    }).toThrow("setRealtimeDepsForTests is for tests only.");
  });
});
