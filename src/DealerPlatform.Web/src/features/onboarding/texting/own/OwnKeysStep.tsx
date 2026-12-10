import { useEffect, useRef, useState } from "react";
import { useAuth } from "../../../../app/useAuth";
import { Button } from "../../../../ui";
import { storedKeyWords } from "../../connectionKeys";
import { ConnectionKeysForm } from "../../ConnectionKeysForm";
import styles from "../../Onboarding.module.css";
import { stepKey } from "../../onboardingModel";
import { describeStepError } from "../../onboardingReasons";
import { dealerConnectionOf, keysVerified } from "../../onboardingStatus";
import { StepPanel } from "../../StepPanel";
import type { Connection } from "../../types";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { ConnectionChangeDialog } from "./ConnectionChangeDialog";

/**
 * Bring-your-own "Keys": the dealer's Twilio keys (`ConnectionKeysForm`), checked by Twilio before they are stored, then "Switch the
 * connection on" (`setConnectionStatus Active`, with a reason and a confirmation) while it is still Draft. Its status is the
 * connection's (`dealerKeysStatus`): no control here marks it done. A refused key entry on a connection whose earlier keys work is
 * said as such: those keys stay in use.
 */
export function OwnKeysStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, blockedBy }: TextingStepProps) {
  const connection = dealerConnectionOf(ready.connections, step.rooftopId);
  // The form stays open while the person works in it, whatever a re-read brings (it is closed by a save or Cancel).
  const [editing, setEditing] = useState(() => connection !== undefined && connection.secretVersion === 0);
  const [switching, setSwitching] = useState(false);
  const [focusAfter, setFocusAfter] = useState(0);
  const summaryRef = useRef<HTMLParagraphElement>(null);
  useEffect(() => {
    if (focusAfter === 0) return;
    // After a save the form is gone; after switching on, the button is gone: the summary line takes focus (queued after the dialog's own).
    const timer = setTimeout(() => {
      summaryRef.current?.focus();
    }, 0);
    return () => {
      clearTimeout(timer);
    };
  }, [focusAfter]);
  const refusedSince = connection?.status === "Draft" && connection.lastError === "twilio-auth-failed";
  const verified = keysVerified(connection) && !refusedSince;
  const lastError = connection !== undefined && connection.status !== "AuthFailed" && !refusedSince ? connection.lastError : null;
  const summary =
    connection === undefined
      ? undefined
      : refusedSince
        ? "Twilio refused the dealer's keys the last time it was asked. Enter working keys before switching the connection on."
        : connection.status === "Active" && verified
          ? `The connection is switched on: ${dealerName}'s texts go through its own Twilio account.`
          : verified
            ? "Twilio accepted the keys. Switch the connection on to use it for texts."
            : undefined;
  return (
    <StepPanel step={step} lastRefreshed={ready.readAt} onRefresh={onRefresh} readOnly={readOnly} runUnavailable={connection === undefined ? blockedWords(blockedBy ?? "Twilio account") : undefined}>
      {connection !== undefined && (
        <>
          {summary !== undefined && (
            <p ref={summaryRef} tabIndex={-1} className={styles.line}>
              {summary}
            </p>
          )}
          {lastError !== null && (
            <div className={styles.inputs}>
              <p className={styles.line}>
                The last keys entered were refused: {describeStepError(lastError).title}{" "}
                {connection.secretVersion > 0 ? "The keys stored before stay in use." : "No keys are stored."}
              </p>
              <p className={styles.muted}>Code for support: {lastError}</p>
            </div>
          )}
          {editing && !readOnly ? (
            <ConnectionKeysForm
              provider="Twilio"
              connection={connection}
              expect={{ key: stepKey(step.definition.track, step.rooftopId, step.definition.id), words: connection.status === "Draft" ? "In progress" : "Done" }}
              onSaved={() => {
                setEditing(false);
                setFocusAfter((n) => n + 1);
              }}
              onCancel={
                connection.secretVersion > 0
                  ? () => {
                      setEditing(false);
                    }
                  : undefined
              }
            />
          ) : (
            <StoredKey connection={connection} />
          )}
          {!readOnly && !editing && (
            <div className={styles.actions}>
              <Button
                variant="secondary"
                onClick={() => {
                  setEditing(true);
                }}
              >
                {connection.secretVersion > 0 ? "Enter new keys" : "Enter the keys"}
              </Button>
              {verified && connection.status === "Draft" && (
                <Button
                  variant="primary"
                  onClick={() => {
                    setSwitching(true);
                  }}
                >
                  Switch the connection on
                </Button>
              )}
            </div>
          )}
        </>
      )}
      {switching && connection !== undefined && (
        <ConnectionChangeDialog
          tenantId={tenantId}
          connection={connection}
          title={`Switch on ${dealerName}'s own Twilio connection?`}
          confirmLabel="Switch it on"
          explain={() => (
            <>
              <p className={styles.line}>From then on this dealer's texts go through their own Twilio account, with the keys Twilio accepted.</p>
              <p className={styles.line}>Stores still send nothing until their own steps are done and staff put them live.</p>
            </>
          )}
          reasonHelp="For example, that the dealer's keys were accepted. It is kept in the dealer's history with your name."
          allowed={(c) =>
            keysVerified(c) && c.status === "Draft" && c.lastError !== "twilio-auth-failed"
              ? undefined
              : c.status === "Draft"
                ? "Twilio's acceptance of the keys is not on record for this connection now, so it cannot be switched on here. Enter working keys first."
                : "This connection is no longer waiting to be switched on: check the Keys step."
          }
          send={(api, change) =>
            api.POST("/ops/tenants/{tenantId}/connections/{connectionId}/status", {
              params: { path: { tenantId, connectionId: change.connection.id }, header: change.header },
              body: { status: "Active", reason: change.reason },
            })
          }
          doneMessage="The connection is switched on."
          expect={{ key: stepKey(step.definition.track, step.rooftopId, step.definition.id), words: "Done" }}
          onClose={() => {
            setSwitching(false);
          }}
          onDone={() => {
            setSwitching(false);
            setFocusAfter((n) => n + 1);
          }}
        />
      )}
    </StepPanel>
  );
}

/** The stored key, read-only (`ConnectionKeysForm` shows the same line above its fields). */
function StoredKey({ connection }: { connection: Connection }) {
  const { operator } = useAuth();
  return <p className={styles.line}>{storedKeyWords(connection, operator?.id) ?? "No keys are stored yet."}</p>;
}
