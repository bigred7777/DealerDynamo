import { useEffect, useId, useRef, useState } from "react";
import { ApiError, toApiError } from "../../api/problem";
import { describeReason } from "../../api/reasonCodes";
import type { components } from "../../api/schema";
import { useAppMutation } from "../../api/useAppMutation";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Button } from "../../ui";
import styles from "./AdministratorInvitations.module.css";

export type PendingAdministrator = components["schemas"]["OpsPendingAdministrator"];

/** What became of the last "Send invitation again" of one person: the lines to show, and whether the button stays. */
interface Outcome {
  lines: string[];
  /** The person is no longer waiting (409: accepted, or withdrawn): nothing to send any more. */
  done: boolean;
  /** Counts the outcomes, so the same words shown twice still take focus again. */
  serial: number;
}

/** The words for a refused or failed send, or undefined for a 401 (the sign-in layer takes over). */
function failureLines(error: unknown, name: string): Omit<Outcome, "serial"> | undefined {
  if (error instanceof ApiError) {
    if (error.status === 401) return undefined;
    // Accepted, or the dealer withdrew the invitation meanwhile: either way nobody is waiting for it.
    if (error.status === 409) return { lines: [`${name} is no longer waiting for an invitation.`], done: true };
    if (error.status === 502) return { lines: ["A new invitation was made, but the email could not be sent. Try again later."], done: false };
    if (error.status === 503) return { lines: ["The dealer's people are being changed right now. Try again in a moment."], done: false };
    // The console's usual failure wording (as the invitation banner after creating a dealer).
    const lines = ["The invitation was not sent again.", error.message];
    if (error.reasonCode !== undefined) {
      const reason = describeReason(error.reasonCode);
      lines.push(reason.title, reason.remedy);
    }
    return { lines, done: false };
  }
  return { lines: ["The invitation was not sent again.", error instanceof Error ? error.message : "Try again."], done: false };
}

/** One administrator who has not accepted: the sentence, "Send invitation again", and what the last send did, in place. */
function PendingRow({ tenantId, person }: { tenantId: string; person: PendingAdministrator }) {
  const name = person.displayName;
  const [outcome, setOutcome] = useState<Outcome | undefined>(undefined);
  const outcomeRef = useRef<HTMLDivElement>(null);
  // One send at a time: a second press before the busy state has rendered sends nothing.
  const runOnce = useSingleFlight();

  // The outcome takes focus, so a keyboard or screen reader user hears what happened where they are (the button may have gone).
  useEffect(() => {
    if (outcome !== undefined) outcomeRef.current?.focus();
  }, [outcome]);

  const show = (next: Omit<Outcome, "serial">) => {
    setOutcome((previous) => ({ ...next, serial: (previous?.serial ?? 0) + 1 }));
  };

  const send = useAppMutation({
    // Nothing of a finished run is kept in the mutation cache.
    gcTime: 0,
    mutationFn: async (userId: string, { api }) => {
      const { error, response } = await api.POST("/ops/tenants/{tenantId}/users/{userId}/invite", {
        params: { path: { tenantId, userId } },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: () => {
      show({ lines: [`The invitation was sent to ${name} again. The earlier link no longer works.`], done: false });
    },
    onError: (error) => {
      const next = failureLines(error, name);
      if (next !== undefined) show(next);
    },
  });

  return (
    <li className={styles.row}>
      <p className={styles.line}>{name} has not accepted the invitation yet.</p>
      {outcome?.done !== true && (
        <Button
          variant="secondary"
          // The visible words lead the name (WCAG 2.5.3); the person's name tells the rows apart. An aria-label, not a hidden span: the
          // button lays its content out as flex items, and browsers then put a space before the comma.
          aria-label={`Send invitation again, ${name}`}
          busy={send.isPending}
          onClick={() => {
            void runOnce(async () => {
              // The outcome is shown by the mutation's own callbacks.
              await send.mutateAsync(person.userId).catch(() => undefined);
            });
          }}
        >
          Send invitation again
        </Button>
      )}
      {outcome !== undefined && (
        <div ref={outcomeRef} tabIndex={-1} className={styles.outcome} key={outcome.serial}>
          {outcome.lines.map((line, index) => (
            <p key={`${String(index)}-${line}`} className={styles.line}>
              {line}
            </p>
          ))}
        </div>
      )}
    </li>
  );
}

/**
 * On a dealer's page in the staff console: the dealership's administrators who were invited and have not accepted yet
 * (`pendingAdministrators` of `GET /ops/tenants/{tenantId}`: id and name, never the address), each with "Send invitation again"
 * (`resendInvite`: a new seven-day link; the earlier one stops working). Nothing when there is no one. The outcome of a send is
 * shown in place and takes focus: sent; the email failed (502: the new invitation stands); no longer waiting (409: accepted or
 * withdrawn meanwhile; the button goes); the dealer's people are being changed (503); otherwise the console's usual failure wording.
 * `DealerLayout` does not show it for a Closed dealer. The dealer's History shows each send as done by "DealerDynamo staff".
 */
export function AdministratorInvitations({ tenantId, pending }: { tenantId: string; pending: readonly PendingAdministrator[] }) {
  const headingId = useId();
  if (pending.length === 0) return null;
  return (
    <section aria-labelledby={headingId} className={styles.section}>
      <h2 id={headingId} className={styles.heading}>
        Administrator invitations
      </h2>
      <ul className={styles.list}>
        {pending.map((person) => (
          <PendingRow key={person.userId} tenantId={tenantId} person={person} />
        ))}
      </ul>
    </section>
  );
}
