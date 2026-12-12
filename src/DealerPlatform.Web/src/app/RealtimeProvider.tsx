import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useImperativeHandle, useRef, useState, type ReactNode, type Ref } from "react";
import { readApi } from "../api/client";
import { createRealtime, type Realtime, type RealtimeKind } from "../api/realtime";
import { chatQueryRoot, createRealtimeSlot, RealtimeContext } from "./realtimeContext";

/** Who the connection is for: the kind of hub, and the signed-in account (operator account id, or dealership user id). */
export interface RealtimeSession {
  kind: RealtimeKind;
  accountId: string;
}

/** For `AuthProvider`: stops the current connection at once, before the session is over (sign-out stops it first). */
export interface RealtimeHandle {
  stopNow(): void;
}

/**
 * Asks the API whether the session still exists after a failed connection attempt: a refused handshake looks like any failure, but
 * a 401 here ends the session through the API client's one handler (`AuthProvider`), which stops the connection. Any other answer
 * changes nothing; the back-off goes on. Not while the browser says it is offline.
 */
function checkSession(kind: RealtimeKind): void {
  if (typeof navigator !== "undefined" && !navigator.onLine) return;
  const check = kind === "staff" ? readApi.GET("/ops/me") : readApi.GET("/api/me");
  void check.catch(() => undefined);
}

/**
 * The realtime connection of the signed-in session, rendered by `AuthProvider`: one fresh connection per session (`kind:accountId`),
 * none without one. Stopped when the session goes (sign-out, expiry, another tab), and stopped for good: a new session gets a new
 * one. On every connect, the first included, chat queries are re-read so a nudge missed meanwhile is caught up.
 */
export function RealtimeProvider({ session, ref, children }: { session: RealtimeSession | undefined; ref?: Ref<RealtimeHandle>; children: ReactNode }) {
  const queryClient = useQueryClient();
  const currentRef = useRef<Realtime | undefined>(undefined);
  const [slot] = useState(createRealtimeSlot);

  useImperativeHandle(ref, () => ({
    stopNow() {
      void currentRef.current?.stop();
    },
  }), []);

  const kind = session?.kind;
  const key = session === undefined ? undefined : `${session.kind}:${session.accountId}`;
  useEffect(() => {
    if (kind === undefined || key === undefined) return undefined;
    const realtime = createRealtime(kind, {
      onAttemptFailed: () => {
        checkSession(kind);
      },
    });
    realtime.onState((state) => {
      if (state === "connected") {
        void queryClient.invalidateQueries({ queryKey: chatQueryRoot });
      }
    });
    currentRef.current = realtime;
    slot.set(realtime);
    void realtime.start();
    return () => {
      if (currentRef.current === realtime) currentRef.current = undefined;
      if (slot.get() === realtime) slot.set(undefined);
      void realtime.stop();
    };
  }, [kind, key, queryClient, slot]);

  return <RealtimeContext value={slot}>{children}</RealtimeContext>;
}
