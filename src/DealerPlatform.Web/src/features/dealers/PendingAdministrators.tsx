import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { ApiError, problemType, toApiError } from "../../api/problem";
import { describeReason } from "../../api/reasonCodes";
import { useAppMutation } from "../../api/useAppMutation";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Button, useToast } from "../../ui";
import { refusalWords, resendBusyLine, sectionWords, type DealerPerson, type PeopleNotice } from "./peopleAccessWords";
import styles from "./PeopleAndAccess.module.css";
import { dealerKey } from "./useDealer";
import { dealerPeopleKey } from "./useDealerPeople";

/** An administrator still to accept their invitation: id and name only. */
export type PendingAdministrator = Pick<DealerPerson, "userId" | "displayName">;

/** What became of the last "Send invitation again" of one person: the lines to show in place. */
interface Outcome {
  lines: string[];
  /** Counts the outcomes, so the same words shown twice still take focus again. */
  serial: number;
}

/**
 * A send refused because the list was out of date: 409 (accepted, or the dealer withdrew the invitation meanwhile: either way nobody
 * is waiting for it) or 404 (the person is gone). The list is read again, which takes the row away, so the section says it.
 */
function staleNotice(error: unknown, name: string): PeopleNotice | undefined {
  if (!(error instanceof ApiError) || error.type === problemType("tenant-closed")) return undefined;
  if (error.status === 409) return { tone: "warn", title: `${name} is no longer waiting for an invitation.`, lines: [refusalWords.listReadAgain] };
  if (error.status === 404) return { tone: "warn", title: refusalWords.gone(name), lines: [refusalWords.listReadAgain] };
  return undefined;
}

/**
 * The words for a refused or failed send, or undefined for a 401 (the sign-in layer takes over), for a Closed dealer (a toast says
 * so, and the section goes) and for a stale list (`staleNotice`).
 */
function failureLines(error: unknown): string[] | undefined {
  if (error instanceof ApiError) {
    if (error.status === 401 || error.type === problemType("tenant-closed")) return undefined;
    if (error.status === 502) return ["A new invitation was made, but the email could not be sent. Try again later."];
    if (error.status === 503) return [resendBusyLine];
    // The console's usual failure wording (as the invitation banner after creating a dealer).
    const lines = ["The invitation was not sent again.", error.message];
    if (error.reasonCode !== undefined) {
      const reason = describeReason(error.reasonCode);
      lines.push(reason.title, reason.remedy);
    }
    return lines;
  }
  return ["The invitation was not sent again.", error instanceof Error ? error.message : "Try again."];
}

/** One administrator who has not accepted: the sentence, "Send invitation again", and what the last send did, in place. */
function PendingRow({
  tenantId,
  dealerName,
  person,
  onNotice,
}: {
  tenantId: string;
  dealerName: string;
  person: PendingAdministrator;
  onNotice: (notice: PeopleNotice) => void;
}) {
  const name = person.displayName;
  const queryClient = useQueryClient();
  const toast = useToast();
  const [outcome, setOutcome] = useState<Outcome | undefined>(undefined);
  const outcomeRef = useRef<HTMLDivElement>(null);
  // One send at a time: a second press before the busy state has rendered sends nothing.
  const runOnce = useSingleFlight();

  // The outcome takes focus, so a keyboard or screen reader user hears what happened where they are (the button may have gone).
  useEffect(() => {
    if (outcome !== undefined) outcomeRef.current?.focus();
  }, [outcome]);

  const show = (lines: string[]) => {
    setOutcome((previous) => ({ lines, serial: (previous?.serial ?? 0) + 1 }));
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
      show([`The invitation was sent to ${name} again. The earlier link no longer works.`]);
    },
    onError: (error) => {
      if (error instanceof ApiError && error.type === problemType("tenant-closed")) {
        // Closed meanwhile: the dealer is read again, and its page becomes read-only (this section goes with it).
        void queryClient.invalidateQueries({ queryKey: dealerKey(tenantId), exact: true });
        void queryClient.invalidateQueries({ queryKey: dealerPeopleKey(tenantId) });
        toast.show(refusalWords.closed(dealerName), { tone: "bad" });
        return;
      }
      const stale = staleNotice(error, name);
      if (stale !== undefined) {
        void queryClient.invalidateQueries({ queryKey: dealerPeopleKey(tenantId) });
        onNotice(stale);
        return;
      }
      const lines = failureLines(error);
      if (lines !== undefined) show(lines);
    },
  });

  return (
    <li className={styles.row}>
      <p className={styles.line}>{name} has not accepted the invitation yet.</p>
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
 * In "People and access" (`PeopleAndAccess`) on a dealer's page in the staff console: the dealership's administrators who were invited
 * and have not accepted yet (from `listTenantPeople`: Invited and administrator; id and name, never the address), each with "Send
 * invitation again" (`resendInvite`: a new seven-day link; the earlier one stops working). Nothing when there is no one. The outcome of
 * a send is shown in place and takes focus: sent; the email failed (502 `invite-email-failed`: the new invitation stands); the dealer's
 * people are being changed (503); otherwise the console's usual failure wording. No longer waiting (409: accepted or withdrawn
 * meanwhile) or no longer listed (404): the list is read again (the row goes) and the section says so (`onNotice`). A Closed dealer
 * (409 `tenant-closed`) is read again and a toast says so. The dealer's History shows each send as done by "DealerDynamo staff".
 */
export function PendingAdministrators({
  tenantId,
  dealerName,
  pending,
  onNotice,
}: {
  tenantId: string;
  dealerName: string;
  pending: readonly PendingAdministrator[];
  /** A send refused because the list was out of date: the section says `notice` (and takes focus). */
  onNotice: (notice: PeopleNotice) => void;
}) {
  if (pending.length === 0) return null;
  return (
    <>
      <h3 className={styles.subheading}>{sectionWords.pendingHeading}</h3>
      <ul className={styles.list}>
        {pending.map((person) => (
          <PendingRow key={person.userId} tenantId={tenantId} dealerName={dealerName} person={person} onNotice={onNotice} />
        ))}
      </ul>
    </>
  );
}
