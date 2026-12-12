import { useEffect, useRef } from "react";
import type { ApiClient } from "../../../api/client";
import { useAppMutation } from "../../../api/useAppMutation";
import { useAuth } from "../../../app/useAuth";
import type { Every } from "../chatQueries";
import type { After } from "./chatTiming";

export type PresenceState = "active" | "away";

export interface PresenceHeartbeatOptions {
  /** The clock (inject `systemNow`). */
  now: () => Date;
  /** Without input for this long, the person is away. Default 5 minutes. */
  idleAfterMs?: number;
  /** How often the current state is sent. Default 60 seconds (the server keeps a state for 150 seconds). */
  everyMs?: number;
  /** The repeating timer (inject `systemEvery`). */
  every: Every;
  /** The one-off timer (inject `systemAfter`). */
  after: After;
  /** No two sends closer than this. Default 10 seconds. */
  minGapMs?: number;
}

/** Input that shows the person is using the app. */
const activityEvents = ["pointerdown", "pointermove", "keydown", "wheel", "touchstart"] as const;
/** Input is noted at most this often (pointer moves come many a second). */
const activityThrottleMs = 1_000;

interface PutAnswer {
  status: number;
  retryAfter: string | null;
}

const put = async (api: ApiClient, state: PresenceState): Promise<PutAnswer> => {
  const { response } = await api.PUT("/api/chat/presence", { body: { state } });
  return { status: response.status, retryAfter: response.headers.get("Retry-After") };
};

/**
 * The signed-in dealership user's status (chat plan Task 8; design C5). While mounted (the dealership areas, `/chat` and `/admin`, never
 * "view as"), it tells the server `active` or `away`:
 * - once at once, then the current state every `everyMs`;
 * - a change of state (idle for `idleAfterMs`, the tab hidden, input again, the tab shown) at once, but never sooner than `minGapMs`
 *   after the last send: a change within the gap is sent when it ends, the latest state only, and nothing if it is what was last sent.
 *   So a tab sends at most seven a minute, well under the server's 30;
 * - after a 429, nothing until its `Retry-After` has passed; after a 403, nothing more (the area handles the lost access);
 * - on sign-out (`beforeSignOut`), it stops and sends `DELETE` before the logout request.
 * Every failure is silent: a status is best effort, and the server forgets it after 150 seconds anyway.
 */
export function usePresenceHeartbeat({ now, idleAfterMs = 300_000, everyMs = 60_000, every, after, minGapMs = 10_000 }: PresenceHeartbeatOptions): void {
  const { beforeSignOut } = useAuth();
  const { mutateAsync: sendState } = useAppMutation({ mutationFn: (state: PresenceState, { api }) => put(api, state) });
  const { mutateAsync: clearState } = useAppMutation({
    mutationFn: async (_: undefined, { api }) => {
      await api.DELETE("/api/chat/presence");
    },
  });
  // The latest functions, for the timers set up once below.
  const sendRef = useRef(sendState);
  const clearRef = useRef(clearState);
  useEffect(() => {
    sendRef.current = sendState;
    clearRef.current = clearState;
  }, [sendState, clearState]);

  useEffect(() => {
    const at = () => now().getTime();
    let stopped = false;
    let lastSent: { state: PresenceState; at: number } | undefined;
    let blockedUntil = 0;
    let idle = false;
    let lastActivity = at();
    let cancelPending: (() => void) | undefined;
    let cancelIdle: (() => void) | undefined;

    const visible = () => document.visibilityState === "visible";
    const wanted = (): PresenceState => (visible() && !idle ? "active" : "away");

    const send = (state: PresenceState) => {
      if (stopped) return;
      const sentAt = at();
      if (sentAt < blockedUntil) return;
      lastSent = { state, at: sentAt };
      sendRef.current(state).then(
        ({ status, retryAfter }) => {
          if (status === 429) {
            const seconds = retryAfter !== null && /^\d+$/.test(retryAfter.trim()) ? Number(retryAfter.trim()) : undefined;
            blockedUntil = at() + (seconds === undefined ? everyMs : seconds * 1_000);
          } else if (status === 403) {
            stop();
          }
        },
        () => undefined,
      );
    };

    const dropPending = () => {
      cancelPending?.();
      cancelPending = undefined;
    };

    /** The state may have changed: send it now, or when the gap since the last send ends. */
    const changed = () => {
      if (stopped) return;
      const state = wanted();
      if (lastSent?.state === state) {
        dropPending();
        return;
      }
      const wait = lastSent === undefined ? 0 : lastSent.at + minGapMs - at();
      if (wait <= 0) {
        dropPending();
        send(state);
      } else {
        cancelPending ??= after(wait, () => {
          cancelPending = undefined;
          const latest = wanted();
          if (lastSent?.state !== latest) send(latest);
        });
      }
    };

    /** Waits for the idle deadline; input meanwhile moves it on (checked when the timer fires, not on every event). */
    const armIdle = (ms: number) => {
      cancelIdle?.();
      cancelIdle = after(ms, () => {
        cancelIdle = undefined;
        const quiet = at() - lastActivity;
        if (quiet >= idleAfterMs) {
          idle = true;
          changed();
        } else {
          armIdle(idleAfterMs - quiet);
        }
      });
    };

    const onActivity = () => {
      const t = at();
      if (!idle && t - lastActivity < activityThrottleMs) return;
      lastActivity = t;
      if (idle) {
        idle = false;
        armIdle(idleAfterMs);
        changed();
      }
    };

    const onVisibility = () => {
      if (visible()) onActivity();
      changed();
    };

    const tick = () => {
      if (lastSent !== undefined && at() - lastSent.at < minGapMs) return;
      dropPending();
      send(wanted());
    };

    for (const type of activityEvents) window.addEventListener(type, onActivity, { passive: true });
    window.addEventListener("focus", onActivity);
    document.addEventListener("visibilitychange", onVisibility);
    // The idle deadline first: at the same moment as a tick, the change of state wins and the tick is not needed.
    armIdle(idleAfterMs);
    const stopEvery = every(everyMs, tick);
    send(wanted());

    function stop() {
      if (stopped) return;
      stopped = true;
      dropPending();
      cancelIdle?.();
      stopEvery();
      for (const type of activityEvents) window.removeEventListener(type, onActivity);
      window.removeEventListener("focus", onActivity);
      document.removeEventListener("visibilitychange", onVisibility);
    }

    const unregister = beforeSignOut(async () => {
      stop();
      try {
        await clearRef.current(undefined);
      } catch {
        // Best effort: the server clears the status at logout too.
      }
    });

    return () => {
      unregister();
      stop();
    };
  }, [after, beforeSignOut, every, everyMs, idleAfterMs, minGapMs, now]);
}
