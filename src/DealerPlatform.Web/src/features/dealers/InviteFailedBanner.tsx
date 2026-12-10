import { useEffect, useRef, useState } from "react";
import { useLocation, useNavigate } from "react-router";
import { ApiError, problemType, reasonCodeOf, toApiError } from "../../api/problem";
import { describeReason } from "../../api/reasonCodes";
import { useAppMutation } from "../../api/useAppMutation";
import { Banner, Button, useToast } from "../../ui";
import styles from "./InviteFailedBanner.module.css";
import { readInviteFailed } from "./inviteState";

/** What happened to the last "Send again". */
type Outcome = { kind: "none" } | { kind: "failed"; lines: string[] } | { kind: "notWaiting" };

/** The words for a failed "Send again", or "notWaiting" when the invitation can no longer be sent (404, 409). */
function outcomeOf(error: unknown): Outcome | undefined {
  if (error instanceof ApiError) {
    if (error.status === 401) return undefined; // the sign-in layer takes over
    if (error.status === 404 || error.status === 409) return { kind: "notWaiting" };
    if (error.status === 502 && error.type === problemType("invite-email-failed")) {
      return { kind: "failed", lines: ["A new invitation was made, but the email could not be sent again. Try again later."] };
    }
    const lines = ["The invitation was not sent again.", error.message];
    const code = reasonCodeOf(error);
    if (code !== undefined) {
      const reason = describeReason(code);
      lines.push(reason.title, reason.remedy);
    }
    return { kind: "failed", lines };
  }
  return { kind: "failed", lines: ["The invitation was not sent again.", error instanceof Error ? error.message : "Try again."] };
}

/**
 * On the dealer's page right after it was created: the invitation email to the first administrator failed, and "Send again" sends a
 * new one (`resendInvite`). Shown only when the new-dealer page said so through router state, which is read once and cleared, so
 * the banner does not come back on reload; state for another dealer, or malformed, is ignored and left alone. Success shows a toast and removes the banner (focus goes to the page heading); a failed
 * email keeps it with the reason; an invitation that is no longer waiting (already accepted, or the user is gone) removes the action.
 *
 * Rendered by `DealerLayout` above the tabs, so it stays on every tab, and keyed by the dealer id, so it never carries one dealer's
 * administrator to another dealer.
 */
export function InviteFailedBanner({ tenantId }: { tenantId: string }) {
  const location = useLocation();
  const navigate = useNavigate();
  const toast = useToast();
  // Read once: the state is cleared below, so a reload does not show the banner again. Only state for this dealer counts.
  const [adminUserId] = useState(() => readInviteFailed(location.state, tenantId));
  const [sent, setSent] = useState(false);
  const [outcome, setOutcome] = useState<Outcome>({ kind: "none" });
  const wrapperRef = useRef<HTMLDivElement>(null);

  // Clear only this banner's own state: other state on a dealer page belongs to whoever put it there.
  const ownStatePresent = readInviteFailed(location.state, tenantId) !== undefined;
  useEffect(() => {
    if (ownStatePresent) {
      void navigate({ pathname: location.pathname, search: location.search, hash: location.hash }, { replace: true, state: null });
    }
  }, [ownStatePresent, location.pathname, location.search, location.hash, navigate]);

  const resend = useAppMutation({
    // Nothing of a finished run is kept in the mutation cache.
    gcTime: 0,
    mutationFn: async (userId: string, { api }) => {
      const { error, response } = await api.POST("/ops/tenants/{tenantId}/users/{userId}/invite", {
        params: { path: { tenantId, userId } },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: () => {
      toast.show("Invitation sent.");
      // The button that was pressed goes away with the banner: the page heading takes focus.
      wrapperRef.current?.closest("main")?.querySelector<HTMLElement>("h1")?.focus();
      setSent(true);
    },
    onError: (error) => {
      const next = outcomeOf(error);
      if (next === undefined) return;
      setOutcome(next);
      // The action goes away: focus the banner, which now says why.
      if (next.kind === "notWaiting") wrapperRef.current?.focus();
    },
  });

  if (adminUserId === undefined || sent) return null;

  return (
    <div ref={wrapperRef} tabIndex={-1} className={styles.wrapper}>
      <Banner tone="bad" title="The dealer was created but the invitation email could not be sent.">
        {outcome.kind === "notWaiting" ? (
          <p className={styles.line}>The invitation is no longer waiting to be accepted, so there is nothing to send again.</p>
        ) : (
          <>
            {outcome.kind === "failed" ? (
              outcome.lines.map((line, index) => (
                <p key={`${String(index)}-${line}`} className={styles.line}>
                  {line}
                </p>
              ))
            ) : (
              <p className={styles.line}>The administrator cannot sign in until they get the invitation.</p>
            )}
            <Button
              variant="secondary"
              busy={resend.isPending}
              onClick={() => {
                resend.mutate(adminUserId);
              }}
            >
              Send again
            </Button>
          </>
        )}
      </Banner>
    </div>
  );
}
