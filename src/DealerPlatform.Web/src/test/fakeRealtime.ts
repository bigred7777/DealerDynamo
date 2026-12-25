import { setRealtimeDepsForTests, type ConnectFn, type HubLink, type Schedule } from "../api/realtime";

/**
 * A fake of the hubs for tests, installed for every test by `setup.ts` in place of the SignalR connection, so no test opens a socket.
 * Connects succeed at once unless the test says otherwise; nothing waits in real time: a retry the realtime client schedules runs only
 * when the test calls `retryNow()`. Wrap calls that change what the app shows in `act()`.
 */
export interface FakeHubConnection {
  /** The hub address the client connected to. */
  readonly url: string;
  /** True until the client stops it or the test drops it. */
  live: boolean;
  /** What the server sends on this connection, whether or not it is still live (a late frame). */
  send(method: string, ...args: unknown[]): void;
}

export interface FakeRealtime {
  /** Every connection attempt, in order, by hub address. */
  readonly starts: { url: string }[];
  /** How many live connections the client has stopped. */
  readonly stopCount: () => number;
  /** Every connection that was opened, in order (stopped and dropped ones included). */
  readonly connections: FakeHubConnection[];
  /** The delays of every retry the client scheduled, in milliseconds, in order (not its other timers). */
  readonly delays: number[];
  /** The addresses of the live connections. */
  openUrls(): string[];
  /** How many scheduled retries are waiting. */
  pendingRetries(): number;
  /** The server sends `chat(type, payload)` on every live connection. */
  emit(type: string, payload: unknown): void;
  /** The server sends a CRM event, `notify(type, payload)`, `assigned(type, payload)` or `handedOver(type, payload)`, on every live connection. */
  emitCrm(method: "notify" | "assigned" | "handedOver", type: string, payload: unknown): void;
  /** The server invokes `method(...args)` on every live connection (for malformed input). */
  emitRaw(method: string, ...args: unknown[]): void;
  /** The server closes every live connection; the next connects succeed (unless refused). */
  close(): void;
  /** The connection is lost: every live connection closes, and connects fail until `restore()`. */
  drop(): void;
  /** Connects succeed again. */
  restore(): void;
  /** Connects fail (a refused handshake looks like any failure to the client), until `restore()`. */
  refuse(): void;
  /** Connects wait until `release()`. */
  hold(): void;
  /** Lets every held connect finish (successfully, unless refused meanwhile) and stops holding. */
  release(): void;
  /** Runs every waiting retry now. */
  retryNow(): void;
  /** Runs every waiting attempt timeout now (as if 20 seconds passed with a connect unanswered). */
  timeOutAttempts(): void;
  /** Runs every waiting "connected long enough" timer now (as if 30 seconds passed connected). */
  steady(): void;
}

/** The fake with what `setup.ts` needs: the connect and schedule it installs, and whether a connection is still live. */
interface InstalledFake extends FakeRealtime {
  connect: ConnectFn;
  schedule: Schedule;
  hasOpen(): boolean;
}

let current: InstalledFake | undefined;

function createFake(): InstalledFake {
  const starts: { url: string }[] = [];
  const connections: FakeHubConnection[] = [];
  const delays: number[] = [];
  const timers = { retry: new Set<() => void>(), "attempt-timeout": new Set<() => void>(), steady: new Set<() => void>() };
  const retries = timers.retry;
  const held: (() => void)[] = [];
  const closers = new Map<FakeHubConnection, () => void>();
  let stops = 0;
  let refusing = false;
  let holding = false;

  const open = (url: string, receive: Parameters<ConnectFn>[1], closed: () => void): HubLink => {
    const connection: FakeHubConnection = {
      url,
      live: true,
      send: (method, ...args) => {
        receive(method, args);
      },
    };
    connections.push(connection);
    closers.set(connection, closed);
    return {
      // As SignalR: stopping a connection reports it closed too (onclose), before the stop finishes.
      stop: () => {
        if (!connection.live) return Promise.resolve();
        connection.live = false;
        stops += 1;
        return Promise.resolve().then(() => {
          closers.get(connection)?.();
        });
      },
    };
  };

  const connect: ConnectFn = (url, receive, closed, signal) => {
    starts.push({ url });
    // As the real connect: a connect the client has given up (stopped, or timed out) opens nothing.
    const settle = (): Promise<HubLink> =>
      refusing || signal.aborted ? Promise.reject(new Error("The connection failed.")) : Promise.resolve(open(url, receive, closed));
    if (!holding) return settle();
    return new Promise<HubLink>((resolve, reject) => {
      held.push(() => {
        settle().then(resolve, reject);
      });
    });
  };

  const schedule: Schedule = (ms, run, purpose) => {
    if (purpose === "retry") delays.push(ms);
    const set = timers[purpose];
    const entry = () => {
      run();
    };
    set.add(entry);
    return () => {
      set.delete(entry);
    };
  };
  const runAll = (set: Set<() => void>) => {
    const due = [...set];
    set.clear();
    for (const run of due) run();
  };

  const live = () => connections.filter((c) => c.live);

  return {
    starts,
    stopCount: () => stops,
    connections,
    delays,
    openUrls: () => live().map((c) => c.url),
    pendingRetries: () => retries.size,
    emit: (type, payload) => {
      for (const c of live()) c.send("chat", type, payload);
    },
    emitCrm: (method, type, payload) => {
      for (const c of live()) c.send(method, type, payload);
    },
    emitRaw: (method, ...args) => {
      for (const c of live()) c.send(method, ...args);
    },
    close: () => {
      for (const c of live()) {
        c.live = false;
        closers.get(c)?.();
      }
    },
    drop: () => {
      refusing = true;
      for (const c of live()) {
        c.live = false;
        closers.get(c)?.();
      }
    },
    restore: () => {
      refusing = false;
    },
    refuse: () => {
      refusing = true;
    },
    hold: () => {
      holding = true;
    },
    release: () => {
      holding = false;
      for (const finish of held.splice(0)) finish();
    },
    retryNow: () => {
      runAll(retries);
    },
    timeOutAttempts: () => {
      runAll(timers["attempt-timeout"]);
    },
    steady: () => {
      runAll(timers.steady);
    },
    connect,
    schedule,
    hasOpen: () => live().length > 0,
  };
}

/** The fake hubs of the current test. */
export function fakeRealtime(): FakeRealtime {
  if (current === undefined) {
    throw new Error("The fake realtime connection is installed by setup.ts for browser-environment tests only.");
  }
  return current;
}

/** For `setup.ts`, before each test: a fresh fake in place of the SignalR connection. */
export function installFakeRealtime(): void {
  current = createFake();
  setRealtimeDepsForTests({ connect: current.connect, schedule: current.schedule });
}

/**
 * For `setup.ts`, after each test and after `cleanup()` (which unmounts the app, so its connection should be stopped): forgets the
 * fake, and fails the test if a connection is still live.
 */
export function uninstallFakeRealtime(): void {
  const fake = current;
  current = undefined;
  setRealtimeDepsForTests(undefined);
  if (fake?.hasOpen() === true) {
    throw new Error(`The test left a realtime connection open: ${fake.openUrls().join(", ")}`);
  }
}
