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
 * for as long as the instance runs, from the first step again after each successful connect. A refused handshake looks to the browser
 * like any failure, so after a failed attempt `onAttemptFailed` lets the caller ask the API whether the session still exists.
 */

export type RealtimeKind = "dealer" | "staff";

/** The hub address for each kind of session. */
export const hubUrls = { dealer: "/hubs/notifications", staff: "/hubs/staff" } as const satisfies Record<RealtimeKind, string>;

/** Milliseconds before each retry, by consecutive failure; the last one repeats without limit. */
export const retryDelaysMs = [0, 2000, 5000, 10_000, 30_000] as const;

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
 * if an open connection is lost (not when it is stopped, and not when the attempt itself fails: the promise rejects then).
 */
export type ConnectFn = (url: string, receive: (method: string, args: readonly unknown[]) => void, closed: () => void) => Promise<HubLink>;

/** Runs `run` after `ms` milliseconds; returns a function that cancels it. */
export type Schedule = (ms: number, run: () => void) => () => void;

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
  state(): RealtimeState;
  /** Calls `handler` on each change of state; returns a function that unsubscribes. */
  onState(handler: (state: RealtimeState) => void): () => void;
}

/** The server's client methods: `chat` is read, the other two are known and ignored (so SignalR has a handler for each). */
const hubMethods = ["chat", "notify", "assigned"] as const;

/** The default connection: the SignalR client, loaded on first use so signed-out pages (and tests) never load it. */
const signalRConnect: ConnectFn = async (url, receive, closed) => {
  const signalR = await import("@microsoft/signalr");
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
  let cancelRetry: (() => void) | undefined;
  let failures = 0;
  const handlers = new Map<ChatNudgeType, Set<(payload: never) => void>>();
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

  const scheduleRetry = () => {
    const delay = retryDelaysMs[Math.min(failures, retryDelaysMs.length - 1)] ?? 30_000;
    failures += 1;
    const cancel = schedule(delay, () => {
      if (cancelRetry !== cancel) return;
      cancelRetry = undefined;
      attemptNow();
    });
    cancelRetry = cancel;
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
    const receive = (method: string, args: readonly unknown[]) => {
      if (!current() || link === undefined || method !== "chat") return;
      if (sessionEnded()) {
        void stop();
        return;
      }
      dispatch(args[0], args[1]);
    };
    const closed = () => {
      if (!current() || link === undefined) return;
      link = undefined;
      if (sessionEnded()) {
        void stop();
        return;
      }
      setState("reconnecting");
      scheduleRetry();
    };
    let opening: Promise<HubLink>;
    try {
      opening = connect(url, receive, closed);
    } catch {
      opening = Promise.reject(new Error("The connection failed."));
    }
    opening.then(
      (opened) => {
        if (!current() || sessionEnded()) {
          void quietly(opened.stop());
          if (!stopped) void stop();
          return;
        }
        link = opened;
        failures = 0;
        setState("connected");
      },
      () => {
        if (!current()) return;
        if (sessionEnded()) {
          void stop();
          return;
        }
        setState("reconnecting");
        scheduleRetry();
        try {
          onAttemptFailed?.();
        } catch {
          // The check is the caller's; the loop goes on.
        }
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
    cancelRetry?.();
    cancelRetry = undefined;
    document.removeEventListener("visibilitychange", wake);
    window.removeEventListener("online", wake);
    const open = link;
    link = undefined;
    handlers.clear();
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
