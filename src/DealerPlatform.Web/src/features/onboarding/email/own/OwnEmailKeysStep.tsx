import { useEffect, useRef, useState } from "react";
import { useAuth } from "../../../../app/useAuth";
import { Button, Table } from "../../../../ui";
import { storedKeyWords } from "../../connectionKeys";
import { ConnectionKeysForm } from "../../ConnectionKeysForm";
import styles from "../../Onboarding.module.css";
import { stepKey } from "../../onboardingModel";
import { keysVerified } from "../../onboardingStatus";
import { useStepError } from "../../reasonChannel";
import { StepPanel } from "../../StepPanel";
import { ConnectionChangeDialog } from "../../texting/own/ConnectionChangeDialog";
import type { Connection } from "../../types";
import { dealerEmailConnection } from "../emailState";
import { blockedWords, type EmailStepProps } from "../stepProps";
import { sendGridPermissions } from "./permissions";

/**
 * Bring-your-own "Keys": the dealer's SendGrid API key (`ConnectionKeysForm`, provider SendGrid), checked by SendGrid before it is
 * stored (all eight permissions listed here), then "Switch the connection on" (`setConnectionStatus Active`, with a reason and a
 * confirmation) while it is still Draft. Its status is the connection's (`dealerKeysStatus`): no control here marks it done. A refused
 * key on a connection whose earlier key works is said as such: that key stays in use.
 */
export function OwnEmailKeysStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, blockedBy }: EmailStepProps) {
  const describeStepError = useStepError();
  const connection = dealerEmailConnection(ready.connections);
  const [editing, setEditing] = useState(() => connection !== undefined && connection.secretVersion === 0);
  const [switching, setSwitching] = useState(false);
  const [focusAfter, setFocusAfter] = useState(0);
  const summaryRef = useRef<HTMLParagraphElement>(null);
  useEffect(() => {
    if (focusAfter === 0) return;
    const timer = setTimeout(() => {
      summaryRef.current?.focus();
    }, 0);
    return () => {
      clearTimeout(timer);
    };
  }, [focusAfter]);
  const refusedSince = connection?.status === "Draft" && connection.lastError === "sendgrid-auth-failed";
  const verified = keysVerified(connection) && !refusedSince;
  const lastError = connection !== undefined && connection.status !== "AuthFailed" && !refusedSince ? connection.lastError : null;
  const summary =
    connection === undefined
      ? undefined
      : refusedSince
        ? "SendGrid refused the dealer's key the last time it was asked. Enter a working key before switching the connection on."
        : connection.status === "Active" && verified
          ? `The connection is switched on: ${dealerName}'s email goes through its own SendGrid account.`
          : verified
            ? "SendGrid accepted the key. Switch the connection on to use it for email."
            : undefined;
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      runUnavailable={connection === undefined ? blockedWords(blockedBy ?? "SendGrid account") : undefined}
    >
      <Table
        columns={[
          { key: "scope", header: "Permission", rowHeader: true, cell: (p: (typeof sendGridPermissions)[number]) => p.scope },
          { key: "why", header: "Why", cell: (p: (typeof sendGridPermissions)[number]) => p.why },
        ]}
        rows={[...sendGridPermissions]}
        rowKey={(p) => p.scope}
        caption="The permissions the dealer's SendGrid API key needs"
        empty="None."
      />
      <p className={styles.line}>
        The key needs all eight permissions, and preferably no others. SendGrid checks them before the key is stored; a key without one is refused.
      </p>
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
                The last key entered was refused: {describeStepError(lastError).title}{" "}
                {connection.secretVersion > 0 ? "The key stored before stays in use." : "No key is stored."}
              </p>
              <p className={styles.muted}>Code for support: {lastError}</p>
            </div>
          )}
          {editing && !readOnly ? (
            <ConnectionKeysForm
              provider="SendGrid"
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
                {connection.secretVersion > 0 ? "Enter a new key" : "Enter the key"}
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
          title={`Switch on ${dealerName}'s own SendGrid connection?`}
          confirmLabel="Switch it on"
          explain={() => (
            <>
              <p className={styles.line}>From then on this dealer's email goes through their own SendGrid account, with the key SendGrid accepted.</p>
              <p className={styles.line}>Stores still send nothing until the remaining steps are done and staff put email live.</p>
            </>
          )}
          reasonHelp="For example, that the dealer's key was accepted. It is kept in the dealer's history with your name."
          allowed={(c) =>
            keysVerified(c) && c.status === "Draft" && c.lastError !== "sendgrid-auth-failed"
              ? undefined
              : c.status === "Draft"
                ? "SendGrid's acceptance of the key is not on record for this connection now, so it cannot be switched on here. Enter a working key first."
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

/** The stored key, read-only (`ConnectionKeysForm` shows the same line above its field). */
function StoredKey({ connection }: { connection: Connection }) {
  const { operator } = useAuth();
  return <p className={styles.line}>{storedKeyWords(connection, operator?.id) ?? "No key is stored yet."}</p>;
}
