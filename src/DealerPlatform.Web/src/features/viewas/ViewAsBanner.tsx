import { useEffect, useRef, useState } from "react";
import { ApiError, problemType, reasonCodeOf, toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { useAppMutation } from "../../api/useAppMutation";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Button, type Tone } from "../../ui";
import shared from "../../ui/shared.module.css";
import type { SessionEndReason } from "../admin/area/sessionEnd";
import type { ViewAsClock } from "./clock";
import { offsetOf, readSessionList, sessionFromList } from "./sessionApi";
import type { ViewAsSession } from "./sessionStore";
import { warningMs } from "./timing";
import styles from "./ViewAsBanner.module.css";
import {
  bannerLead,
  bannerRecorded,
  capText,
  renewedAnnouncement,
  renewFailedLine,
  stopUnconfirmedToast,
  stoppedToast,
  suspendedLine,
  timeLeftText,
  warningAnnouncement,
} from "./viewAsWords";

export interface ViewAsBannerProps {
  /** The dealer's name (from the area's overview), or "the dealer" until it arrives. */
  name: string;
  suspended: boolean;
  session: ViewAsSession;
  /** The time left (`useTimeLeft`). */
  msLeft: number;
  clock: ViewAsClock;
  /** The session was renewed (here or, as the list showed, in another tab). */
  onRenewed: (session: ViewAsSession) => void;
  /** The server says the session is over: stop the view with the notice for `reason`. */
  onLost: (reason: SessionEndReason) => void;
  /** Leave the view for the dealer's page, with this toast. */
  onLeave: (toast: string, tone?: Tone) => void;
  /** Stop was pressed (before its answer). */
  onStopPressed: () => void;
  /** The view is stopping or has gone: a late renewal's answer is then ignored. */
  isStopped: () => boolean;
}

/**
 * The banner of a view as the dealer: who is being viewed and that changes are recorded as staff acting for the dealer, a line for a
 * Suspended dealer, the time left in words (updated each minute, not announced), "Stay 30 more minutes" from 5 minutes left (announced
 * once when the 5 minutes begin), the 8-hour cap once reached, and "Stop and return to staff console".
 *
 * - Renew (`renewImpersonation`): the new end is shown and announced, and focus moves to the time line (the button pressed has gone).
 *   A 409 `impersonation-expired` may be another tab's renewal at the same moment: the list is read, and the staff member's session,
 *   still listed, is taken with its end; otherwise the view stops. 409 `tenant-closed`, 403 and 404 stop it too. No answer: said here.
 * - Stop (`endImpersonation`): 204 or 404 leave with "You stopped viewing". Any other outcome leaves too, saying the end was not
 *   confirmed and when the view ends by itself.
 */
export function ViewAsBanner({ name, suspended, session, msLeft, clock, onRenewed, onLost, onLeave, onStopPressed, isStopped }: ViewAsBannerProps) {
  const runOnce = useSingleFlight();
  const timeRef = useRef<HTMLParagraphElement>(null);
  const [announcement, setAnnouncement] = useState("");
  const [warned, setWarned] = useState(false);
  const [renewFailed, setRenewFailed] = useState(false);
  const [focusTime, setFocusTime] = useState(0);
  const { tenantId, sessionId } = session;
  const localEnd = session.expiresAt - session.offsetMs;
  const capReached = session.capAt - session.expiresAt < 1000;
  const warn = msLeft > 0 && msLeft <= warningMs;

  // Following the time left during render (the accepted pattern): the warning is said once each time the last 5 minutes begin.
  if (warn && !warned) {
    setWarned(true);
    setAnnouncement(warningAnnouncement);
  } else if (!warn && warned && msLeft > warningMs) {
    setWarned(false);
  }

  useEffect(() => {
    if (focusTime > 0) timeRef.current?.focus();
  }, [focusTime]);

  const renew = useAppMutation({
    // Nothing of a finished run (the session id) is kept in the mutation cache.
    gcTime: 0,
    mutationFn: async (id: string, { api }) => {
      const { data, error, response } = await api.POST("/ops/tenants/{tenantId}/impersonation/{sessionId}/renew", {
        params: { path: { tenantId, sessionId: id } },
      });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return { expiresAt: Date.parse(data.expiresAt), offsetMs: offsetOf(response, clock) };
    },
  });
  const end = useAppMutation({
    gcTime: 0,
    mutationFn: async (id: string, { api }) => {
      const { error, response } = await api.DELETE("/ops/tenants/{tenantId}/impersonation/{sessionId}", { params: { path: { tenantId, sessionId: id } } });
      if (!response.ok && response.status !== 404) throw toApiError(response, error);
    },
  });

  const renewed = (next: ViewAsSession) => {
    onRenewed(next);
    setAnnouncement(renewedAnnouncement(next.expiresAt - next.offsetMs));
    setFocusTime((count) => count + 1);
  };

  const stay = () => {
    void runOnce(async () => {
      setRenewFailed(false);
      try {
        const answer = await renew.mutateAsync(sessionId);
        if (isStopped()) return;
        renewed({ ...session, ...answer });
      } catch (error) {
        // A late answer, after the view stopped or was left: nothing more to do or say.
        if (isSessionEnded(error) || isStopped()) return;
        if (error instanceof ApiError && error.status < 500) {
          if (error.status === 401) return; // the sign-in layer takes over
          const code = reasonCodeOf(error);
          if (code === "tenant-closed") {
            onLost("tenant-closed");
            return;
          }
          // The renew refusal is a problem type of its own (409 `impersonation-expired`), with no `reasonCode` member.
          if (error.status === 409 && error.type === problemType("impersonation-expired")) {
            // Ended, expired, past 8 hours, or renewed at the same moment in another tab: the list tells.
            const fresh = await readSessionList(tenantId, clock).catch(() => undefined);
            if (isStopped()) return;
            const listed = fresh?.sessions.find((s) => s.mine && s.sessionId === sessionId);
            if (fresh !== undefined && listed !== undefined) {
              renewed(sessionFromList(tenantId, listed, fresh.offsetMs));
              return;
            }
            onLost(session.expiresAt - (clock.now().getTime() + session.offsetMs) <= 0 ? "impersonation-expired" : "impersonation-ended");
            return;
          }
          onLost("impersonation-invalid");
          return;
        }
        setRenewFailed(true);
        setAnnouncement(renewFailedLine);
      }
    });
  };

  const stop = () => {
    void runOnce(async () => {
      onStopPressed();
      try {
        await end.mutateAsync(sessionId);
      } catch (error) {
        if (isSessionEnded(error) || (error instanceof ApiError && error.status === 401)) return;
        onLeave(stopUnconfirmedToast(name, localEnd), "warn");
        return;
      }
      onLeave(stoppedToast(name));
    });
  };

  return (
    <div className={styles.banner}>
      <div className={styles.text}>
        <p className={styles.line}>
          <strong>{bannerLead(name)}</strong> {bannerRecorded}
        </p>
        {suspended && <p className={styles.line}>{suspendedLine}</p>}
        <p ref={timeRef} tabIndex={-1} className={styles.time}>
          {timeLeftText(msLeft, localEnd)}
        </p>
        {capReached && <p className={styles.line}>{capText(localEnd)}</p>}
        {renewFailed && <p className={styles.line}>{renewFailedLine}</p>}
      </div>
      <div className={styles.actions}>
        {warn && !capReached && (
          <Button variant="primary" busy={renew.isPending} disabled={end.isPending} onClick={stay}>
            Stay 30 more minutes
          </Button>
        )}
        <Button variant="secondary" busy={end.isPending} disabled={renew.isPending} onClick={stop}>
          Stop and return to staff console
        </Button>
      </div>
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden} data-testid="view-as-announcer">
        {announcement}
      </span>
    </div>
  );
}
