import { currentSessionGeneration } from "./queryClient";

/**
 * The app's one realtime connection: the only module that may load the SignalR client (ESLint and
 * config/realtimeImports.test.ts keep it so). A signed-in dealership user connects to the dealership hub, a staff member to the
 * staff hub; `RealtimeProvider` (src/app) starts one instance per session and stops it when the session ends.
 *
 * The hubs only nudge: a nudge carries identifiers and a counter, never text, and the screens then read through the API client. So a
 * lost nudge costs a delay, never a message, and nothing here logs, throws or shows a nudge's content: a malformed one is dropped.
 *
 * The connection: WebSockets only, negotiation skipped (the negotiate endpoint is a POST and the hubs allow WebSockets only), the
 * sign-in cookie authenticates the handshake. Reconnecting is this module's own loop, for the first start as for a lost connection
 * (the client's automatic reconnect does not cover a failed first start): retries after 0, 2, 5 and 10 seconds, then every 30 seconds
 * for as long as the instance runs. An attempt unanswered for 20 seconds is given up as failed; a connection that closes within 30
 * seconds of opening counts as a failed attempt too; only one that stayed up that long resets the back-off to its first step. A refused handshake looks to the browser
 * like any failure, so after a failed attempt `onAttemptFailed` lets the caller ask the API whether the session still exists.
 */

export type RealtimeKind = "dealer" | "staff";

/** The hub address for each kind of session. */
export const hubUrls = { dealer: "/hubs/notifications", staff: "/hubs/staff" } as const satisfies Record<RealtimeKind, string>;

/** Milliseconds before each retry, by consecutive failure; the last one repeats without limit. */
export const retryDelaysMs = [0, 2000, 5000, 10_000, 30_000] as const;

/** How long one attempt may wait for its connect to be answered before it is given up as failed. */
export const attemptTimeoutMs = 20_000;

/**
 * How long a connection must stay up before the back-off starts again from its first step. One that closes sooner counts as a failed
 * attempt, so a server that accepts the handshake and then closes at once is retried at the back-off's pace, not in a tight loop.
 */
export const steadyAfterMs = 30_000;

/** What the server's `chat(type, payload)` says, by type. */
export interface ChatNudges {
  /** A conversation the user belongs to has message `seq` (dealership hub). */
  message: { threadId: string; seq: number };
  /** A colleague's status changed (dealership hub). */
  presence: { userId: string };
  /** A dealership's support conversation has message `seq` (staff hub). */
  support: { tenantId: string; seq: number };
}
export type ChatNudgeType = keyof ChatNudges;

/**
 * The CRM events the dealership hub sends as `notify(type, payload)` to every user of the dealership and as `assigned(type, payload)`
 * to the person the event names (the lead's new salesperson, the owner of a customer's reply, the salesperson of a showroom visit that
 * started, that they are asked to come back to, or that was handed to them). A visit handed over also goes to its earlier salesperson, as
 * `handedOver(type, payload)`. Every other type is dropped.
 */
export const crmNudgeTypes = [
  "crm.lead.created",
  "crm.lead.assigned",
  "crm.lead.unassigned",
  "crm.lead.sla_breached",
  "crm.opportunity.status_changed",
  "crm.message.received",
  "crm.appointment.scheduled",
  "crm.appointment.changed",
  "crm.upqueue.changed",
  "crm.showroom.visit_started",
  "crm.showroom.visit_ended",
  "crm.showroom.visit_called",
  "crm.showroom.visit_handed_over",
] as const;
export type CrmNudgeType = (typeof crmNudgeTypes)[number];

/**
 * A CRM nudge as the screens get it: the type, whether it came addressed to this person (`assigned`, `handedOver`) or to everyone
 * (`notify`), the store, and the record ids it carries. Ids only, each checked to be a GUID; nothing else of the payload is copied.
 */
export interface CrmNudge {
  type: CrmNudgeType;
  /** Came through `assigned`: the event names this person (the lead is now theirs, the reply is theirs to answer, the visitor is theirs). */
  personal: boolean;
  /** Came through `handedOver`: a visit that was this person's is now somebody else's (`toUserId`). */
  handedAway?: true;
  rooftopId: string;
  leadId?: string;
  customerId?: string;
  opportunityId?: string;
  appointmentId?: string;
  messageId?: string;
  visitId?: string;
  /** The salesperson of a showroom visit. */
  salespersonId?: string;
  /** Whose a visit that was handed over was (none: nobody's), and whose it is now. */
  fromUserId?: string;
  toUserId?: string;
  /** The person who caused it, when one did (`crm.lead.assigned`, a showroom visit's start, call or handover): a person is not told of their own action as news. */
  actorUserId?: string;
  /** The person the event names (the lead's assignee, the reply's owner): tells two events about one record apart. */
  assignedUserId?: string;
}

/** The optional ids a CRM nudge may carry, copied only when each is a GUID. */
const crmIdFields = ["leadId", "customerId", "opportunityId", "appointmentId", "messageId", "visitId", "salespersonId", "fromUserId", "toUserId", "actorUserId", "assignedUserId"] as const;

/**
 * `connecting`: started, never connected yet. `connected`. `reconnecting`: the connection was lost, or an attempt failed, and a retry
 * is due. `stopped`: not started, or stopped for good.
 */
export type RealtimeState = "connecting" | "connected" | "reconnecting" | "stopped";

/** A live connection, as far as this module needs it. */
export interface HubLink {
  stop(): Promise<void>;
}

/**
 * Opens a connection to the hub at `url`. `receive` gets every server-to-client invocation by method name; `closed` is called once
 * when an open connection closes: lost, or stopped (SignalR reports a stop as a close too; the client ignores a close of a link it has
 * stopped or let go). Not when the attempt itself fails: the promise rejects then.
 */
export type ConnectFn = (
  url: string,
  receive: (method: string, args: readonly unknown[]) => void,
  closed: () => void,
  signal: AbortSignal,
) => Promise<HubLink>;

/** What a timer is for: the wait before a retry, the limit on one attempt, or the time connected after which the back-off resets. */
export type TimerPurpose = "retry" | "attempt-timeout" | "steady";

/** Runs `run` after `ms` milliseconds; returns a function that cancels it. */
export type Schedule = (ms: number, run: () => void, purpose: TimerPurpose) => () => void;

export interface RealtimeDeps {
  connect?: ConnectFn | undefined;
  schedule?: Schedule | undefined;
  /** Called after each failed connection attempt (not after a lost connection). */
  onAttemptFailed?: (() => void) | undefined;
}

export interface Realtime {
  /** Starts connecting and returns at once; the loop runs until `stop()`. Does nothing once started or stopped. */
  start(): Promise<void>;
  /** Stops for good: the live connection, any retry, and any connect still on its way (dropped when it finishes). */
  stop(): Promise<void>;
  /** Calls `handler` with each valid nudge of `type` for this hub; returns a function that unsubscribes. */
  on<T extends ChatNudgeType>(type: T, handler: (payload: ChatNudges[T]) => void): () => void;
  /** Calls `handler` with each valid CRM nudge (dealership hub only); returns a function that unsubscribes. */
  onCrm(handler: (nudge: CrmNudge) => void): () => void;
  state(): RealtimeState;
  /** Calls `handler` on each change of state; returns a function that unsubscribes. */
  onState(handler: (state: RealtimeState) => void): () => void;
}

/** The server's client methods for the CRM (dealership hub): to everyone, to the person an event names, to a visit's earlier salesperson. */
const crmMethods = ["notify", "assigned", "handedOver"] as const;
type CrmMethod = (typeof crmMethods)[number];
const isCrmMethod = (method: string): method is CrmMethod => (crmMethods as readonly string[]).includes(method);
/** All of them: `chat` is for chat. */
const hubMethods = ["chat", ...crmMethods] as const;

/** The default connection: the SignalR client, loaded on first use so signed-out pages (and tests) never load it. */
const signalRConnect: ConnectFn = async (url, receive, closed, signal) => {
  const signalR = await import("@microsoft/signalr");
  // Stopped (signed out) or given up while the client loaded: no handshake goes out.
  if (signal.aborted) {
    throw new Error("The connection was stopped.");
  }
  const connection = new signalR.HubConnectionBuilder()
    .withUrl(url, { transport: signalR.HttpTransportType.WebSockets, skipNegotiation: true })
    .configureLogging(signalR.LogLevel.None)
    .build();
  for (const method of hubMethods) {
    connection.on(method, (...args: unknown[]) => {
      receive(method, args);
    });
  }
  connection.onclose(() => {
    closed();
  });
  // Stopped or given up during the handshake: stop it there (start() then fails); the loop also stops a link that arrives late.
  signal.addEventListener(
    "abort",
    () => {
      void connection.stop();
    },
    { once: true },
  );
  await connection.start();
  return { stop: () => connection.stop() };
};

const realSchedule: Schedule = (ms, run) => {
  const handle = setTimeout(run, ms);
  return () => {
    clearTimeout(handle);
  };
};

let depsForTests: RealtimeDeps | undefined;

/** For test set-up only: the connect and schedule every instance created without its own uses (the fake hubs). */
export function setRealtimeDepsForTests(deps: RealtimeDeps | undefined): void {
  // Vite replaces the mode when it builds, so in the built app this function only throws.
  if (import.meta.env.MODE !== "test") {
    throw new Error("setRealtimeDepsForTests is for tests only.");
  }
  depsForTests = deps;
}

const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const isGuid = (value: unknown): value is string => typeof value === "string" && guid.test(value);
const isSeq = (value: unknown): value is number => typeof value === "number" && Number.isSafeInteger(value) && value >= 1;
const field = (payload: unknown, name: string): unknown =>
  typeof payload === "object" && payload !== null ? (payload as Record<string, unknown>)[name] : undefined;

/** Each nudge type: the hub it comes from, and its payload checked and copied (known fields only), or undefined if malformed. */
const nudges: { [T in ChatNudgeType]: { hub: RealtimeKind; read(payload: unknown): ChatNudges[T] | undefined } } = {
  message: {
    hub: "dealer",
    read: (payload) => {
      const threadId = field(payload, "threadId");
      const seq = field(payload, "seq");
      return isGuid(threadId) && isSeq(seq) ? { threadId, seq } : undefined;
    },
  },
  presence: {
    hub: "dealer",
    read: (payload) => {
      const userId = field(payload, "userId");
      return isGuid(userId) ? { userId } : undefined;
    },
  },
  support: {
    hub: "staff",
    read: (payload) => {
      const tenantId = field(payload, "tenantId");
      const seq = field(payload, "seq");
      return isGuid(tenantId) && isSeq(seq) ? { tenantId, seq } : undefined;
    },
  },
};
const isNudgeType = (value: unknown): value is ChatNudgeType => typeof value === "string" && Object.hasOwn(nudges, value);

const isCrmNudgeType = (value: unknown): value is CrmNudgeType => typeof value === "string" && (crmNudgeTypes as readonly string[]).includes(value);

/** A CRM nudge checked and copied (the store and the GUID ids only), or undefined when malformed or of a type the screens do not use. */
function readCrmNudge(method: CrmMethod, type: unknown, payload: unknown): CrmNudge | undefined {
  if (!isCrmNudgeType(type)) return undefined;
  const handedAway = method === "handedOver";
  if (handedAway && type !== "crm.showroom.visit_handed_over") return undefined;
  const rooftopId = field(payload, "rooftopId");
  if (!isGuid(rooftopId)) return undefined;
  const nudge: CrmNudge = { type, personal: method !== "notify", ...(handedAway ? { handedAway } : {}), rooftopId };
  for (const name of crmIdFields) {
    const value = field(payload, name);
    if (isGuid(value)) nudge[name] = value;
  }
  return nudge;
}

/** A realtime connection for one session of `kind`. Single use: once stopped it never connects again; make a new one. */
export function createRealtime(kind: RealtimeKind, deps: RealtimeDeps = {}): Realtime {
  const connect = deps.connect ?? depsForTests?.connect ?? signalRConnect;
  const schedule = deps.schedule ?? depsForTests?.schedule ?? realSchedule;
  const onAttemptFailed = deps.onAttemptFailed;
  const url = hubUrls[kind];
  // The session this instance belongs to: once it has ended (or another has started), the instance stops.
  const generation = currentSessionGeneration();

  let state: RealtimeState = "stopped";
  let started = false;
  let stopped = false;
  /** Numbers each attempt; a result or a frame from any attempt but the latest is ignored. */
  let attempt = 0;
  let link: HubLink | undefined;
  /** Set once the live link has stayed up for `steadyAfterMs`: only then is its loss a drop rather than a failed attempt. */
  let linkSteady = false;
  let failures = 0;
  // The timers that may be waiting, each cancelled on stop; and the attempt in flight's abort controller.
  let cancelRetry: (() => void) | undefined;
  let cancelAttemptTimeout: (() => void) | undefined;
  let cancelSteady: (() => void) | undefined;
  let inFlight: AbortController | undefined;
  const handlers = new Map<ChatNudgeType, Set<(payload: never) => void>>();
  const crmHandlers = new Set<(nudge: CrmNudge) => void>();
  const stateHandlers = new Set<(state: RealtimeState) => void>();

  const setState = (next: RealtimeState) => {
    if (state === next) return;
    state = next;
    for (const handler of [...stateHandlers]) {
      try {
        handler(next);
      } catch {
        // One subscriber's failure is not the connection's.
      }
    }
  };

  const sessionEnded = () => currentSessionGeneration() !== generation;

  const quietly = (stopping: Promise<void>) => stopping.catch(() => undefined);

  /**
   * `schedule`, made safe: `run` runs at most once, never after the returned cancel, and a schedule that runs it at once (inside the
   * call) is fine.
   */
  const later = (ms: number, purpose: TimerPurpose, run: () => void): (() => void) => {
    let done = false;
    const cancel = schedule(
      ms,
      () => {
        if (done) return;
        done = true;
        run();
      },
      purpose,
    );
    return () => {
      if (done) return;
      done = true;
      cancel();
    };
  };

  const dispatch = (type: unknown, payload: unknown) => {
    if (!isNudgeType(type) || nudges[type].hub !== kind) return;
    const nudge = nudges[type].read(payload);
    if (nudge === undefined) return;
    for (const handler of [...(handlers.get(type) ?? [])]) {
      try {
        (handler as (payload: typeof nudge) => void)(nudge);
      } catch {
        // A screen's handler failing must not reach the connection or the other handlers.
      }
    }
  };

  /** `notify`, `assigned` and `handedOver` from the dealership hub: CRM nudges. The staff hub never sends them, and none is read from it. */
  const dispatchCrm = (method: CrmMethod, type: unknown, payload: unknown) => {
    if (kind !== "dealer") return;
    const nudge = readCrmNudge(method, type, payload);
    if (nudge === undefined) return;
    for (const handler of [...crmHandlers]) {
      try {
        handler({ ...nudge });
      } catch {
        // A screen's handler failing must not reach the connection or the other handlers.
      }
    }
  };

  const scheduleRetry = () => {
    const delay = retryDelaysMs[Math.min(failures, retryDelaysMs.length - 1)] ?? 30_000;
    failures += 1;
    // An object, not a plain flag: the compiler cannot see that `later` may set it inside the call.
    const retry = { ran: false };
    const cancel = later(delay, "retry", () => {
      retry.ran = true;
      cancelRetry = undefined;
      attemptNow();
    });
    // A schedule that ran it at once has already started the next attempt: nothing is waiting.
    if (!retry.ran) cancelRetry = cancel;
  };

  /** An attempt failed (refused, unanswered, or closed before it had been up long enough): back off, and let the caller check. */
  const attemptFailed = () => {
    setState("reconnecting");
    scheduleRetry();
    try {
      onAttemptFailed?.();
    } catch {
      // The check is the caller's; the loop goes on.
    }
  };

  /** The live link closed. */
  const linkLost = () => {
    link = undefined;
    cancelSteady?.();
    cancelSteady = undefined;
    if (sessionEnded()) {
      void stop();
      return;
    }
    if (linkSteady) {
      // A drop after a steady connection: reconnect from the first step, no check needed.
      setState("reconnecting");
      scheduleRetry();
    } else {
      // Closed soon after it opened (for example a re-check that failed after the handshake): as a failed attempt.
      attemptFailed();
    }
  };

  const attemptNow = () => {
    if (stopped) return;
    if (sessionEnded()) {
      void stop();
      return;
    }
    attempt += 1;
    const mine = attempt;
    const current = () => !stopped && mine === attempt;
    const controller = new AbortController();
    inFlight = controller;
    /** This attempt's link once its connect has been answered and the link taken. */
    let taken: HubLink | undefined;
    let closedEarly = false;
    const receive = (method: string, args: readonly unknown[]) => {
      if (!current() || taken === undefined || link !== taken) return;
      if (method !== "chat" && !isCrmMethod(method)) return;
      if (sessionEnded()) {
        void stop();
        return;
      }
      if (method === "chat") dispatch(args[0], args[1]);
      else dispatchCrm(method, args[0], args[1]);
    };
    const closed = () => {
      if (!current()) return;
      if (taken === undefined) {
        // Closed before the connect was answered: the link it brings is dead.
        closedEarly = true;
        return;
      }
      if (link !== taken) return;
      linkLost();
    };
    const settle = () => {
      cancelAttemptTimeout?.();
      cancelAttemptTimeout = undefined;
      if (inFlight === controller) inFlight = undefined;
    };
    cancelAttemptTimeout = later(attemptTimeoutMs, "attempt-timeout", () => {
      cancelAttemptTimeout = undefined;
      if (!current()) return;
      // Unanswered too long: given up (what it brings later is stopped) and counted as failed.
      attempt += 1;
      if (inFlight === controller) inFlight = undefined;
      controller.abort();
      attemptFailed();
    });
    let opening: Promise<HubLink>;
    try {
      opening = connect(url, receive, closed, controller.signal);
    } catch {
      opening = Promise.reject(new Error("The connection failed."));
    }
    opening.then(
      (opened) => {
        if (!current()) {
          void quietly(opened.stop());
          return;
        }
        settle();
        if (sessionEnded()) {
          void quietly(opened.stop());
          void stop();
          return;
        }
        taken = opened;
        if (closedEarly) {
          void quietly(opened.stop());
          attemptFailed();
          return;
        }
        link = opened;
        linkSteady = false;
        cancelSteady = later(steadyAfterMs, "steady", () => {
          cancelSteady = undefined;
          linkSteady = true;
          failures = 0;
        });
        setState("connected");
      },
      () => {
        if (!current()) return;
        settle();
        if (sessionEnded()) {
          void stop();
          return;
        }
        attemptFailed();
      },
    );
  };

  /** A page shown again, or the network back: a retry that is waiting runs now (the back-off step is kept). */
  const wake = () => {
    if (cancelRetry === undefined || stopped) return;
    if (document.visibilityState !== "visible") return;
    const cancel = cancelRetry;
    cancelRetry = undefined;
    cancel();
    attemptNow();
  };

  const stop = (): Promise<void> => {
    if (stopped) return Promise.resolve();
    stopped = true;
    attempt += 1;
    for (const cancel of [cancelRetry, cancelAttemptTimeout, cancelSteady]) cancel?.();
    cancelRetry = undefined;
    cancelAttemptTimeout = undefined;
    cancelSteady = undefined;
    // A connect in flight gives up before its handshake if it can; if not, its link is stopped when it arrives.
    inFlight?.abort();
    inFlight = undefined;
    document.removeEventListener("visibilitychange", wake);
    window.removeEventListener("online", wake);
    const open = link;
    link = undefined;
    handlers.clear();
    crmHandlers.clear();
    setState("stopped");
    stateHandlers.clear();
    return open === undefined ? Promise.resolve() : quietly(open.stop());
  };

  return {
    start: () => {
      if (started || stopped) return Promise.resolve();
      started = true;
      document.addEventListener("visibilitychange", wake);
      window.addEventListener("online", wake);
      setState("connecting");
      attemptNow();
      return Promise.resolve();
    },
    stop,
    on: (type, handler) => {
      if (stopped) return () => undefined;
      let set = handlers.get(type);
      if (set === undefined) {
        set = new Set();
        handlers.set(type, set);
      }
      const entry = handler as (payload: never) => void;
      set.add(entry);
      return () => {
        handlers.get(type)?.delete(entry);
      };
    },
    onCrm: (handler) => {
      if (stopped) return () => undefined;
      // Wrapped, so the same handler subscribed twice is two subscriptions, each removed by its own unsubscribe.
      const entry = (nudge: CrmNudge) => {
        handler(nudge);
      };
      crmHandlers.add(entry);
      return () => {
        crmHandlers.delete(entry);
      };
    },
    state: () => state,
    onState: (handler) => {
      if (stopped) return () => undefined;
      stateHandlers.add(handler);
      return () => {
        stateHandlers.delete(handler);
      };
    },
  };
}
