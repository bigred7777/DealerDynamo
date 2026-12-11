import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { useForm } from "react-hook-form";
import { Button, Checkbox, Field, TextInput } from "../../../../ui";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { stepKey } from "../../onboardingModel";
import { configValue, dealerConnectionOf } from "../../onboardingStatus";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import type { Connection } from "../../types";
import { connectionsKey } from "../../useOnboarding";
import type { TextingStepProps } from "../stepProps";
import { freshRead } from "../../useProvisioningAction";
import { useStepRun } from "../useStepRun";
import { ConnectionChangeDialog } from "./ConnectionChangeDialog";
import { accountSchema, stopReplyLabel, stopReplyOff, stopReplyOn, stopReplyWords, tickedWrongly, untickedWrongly, type AccountValues } from "./stopReply";

/**
 * Bring-your-own "Twilio account": the dealer's own Twilio account by its Account SID, as a dealer-owned connection (`createConnection`,
 * `{provider: "Twilio", channel: "Sms", ownership: "Dealer", config: {accountSid, providerHandlesStopReply}}`), with the STOP-reply
 * choice and both of its consequences. It creates a Draft connection only: nothing at Twilio. A first run reads the connections again
 * and sends nothing when one exists (the create is not idempotent). The answer's one-time webhook key is dropped unread.
 *
 * Once it exists: the Account SID and the STOP setting, which can be changed with a reason (`setProviderHandlesStopReply`), and, only
 * while no keys are stored, "Use a different Account SID" (switches this connection off with a reason, `setConnectionStatus Disabled`).
 */
export function OwnAccountStep({ tenantId, dealerName, step, ready, onRefresh, readOnly }: TextingStepProps) {
  const queryClient = useQueryClient();
  const connection = dealerConnectionOf(ready.connections, step.rooftopId);
  const {
    register,
    handleSubmit,
    setFocus,
    formState: { errors, isDirty },
  } = useForm<AccountValues>({ resolver: zodResolver(accountSchema), defaultValues: { accountSid: "", stopReplies: false } });
  const run = useStepRun({
    tenantId,
    step,
    send: async (api, values: AccountValues) => {
      const { error, response } = await api.POST("/ops/tenants/{tenantId}/connections", {
        params: { path: { tenantId } },
        body: {
          rooftopId: step.rooftopId,
          provider: "Twilio",
          channel: "Sms",
          ownership: "Dealer",
          config: { accountSid: values.accountSid.trim(), providerHandlesStopReply: values.stopReplies },
        },
      });
      // The answer carries the connection's webhook key, shown once: not needed here, so it is not kept anywhere. The step reads Done
      // once the connection exists, which the outcome says (the rail does not say it again).
      return { data: response.ok ? { status: "Done" } : undefined, error, response };
    },
    alsoRefresh: [connectionsKey(tenantId)],
    alreadyDone: async () => {
      // Only a fresh, successful read tells whether it was made meanwhile (a failed or cancelled one leaves old data): else nothing is
      // created.
      if (!(await freshRead(queryClient, connectionsKey(tenantId)))) return "unread";
      return dealerConnectionOf(queryClient.getQueryData<Connection[]>(connectionsKey(tenantId)) ?? [], step.rooftopId) !== undefined;
    },
  });
  const [changing, setChanging] = useState<"stop" | "disable" | undefined>(undefined);
  // The step opened with no account, and the person was typing one when a re-read found an account someone else saved.
  const [openedEmpty] = useState(connection === undefined);
  const savedByOther = openedEmpty && connection !== undefined && isDirty && run.action.outcome === undefined;
  // After "Use a different Account SID" the button is gone: the Account SID field of the form that replaces it takes focus.
  const [focusSid, setFocusSid] = useState(0);
  useEffect(() => {
    if (focusSid === 0) return;
    const timer = setTimeout(() => {
      setFocus("accountSid");
    }, 0);
    return () => {
      clearTimeout(timer);
    };
  }, [focusSid, setFocus]);
  const refusal = run.action.outcome?.outcome.kind === "refused" ? run.action.outcome.outcome : undefined;
  const sidRefused = refusal?.fieldErrors?.["config.accountSid"] !== undefined;
  const ask = () => {
    void handleSubmit((values) => {
      run.ask(values);
    })();
  };
  const pendingSid = run.pending?.values.accountSid.trim() ?? "";
  const accountSid = configValue(connection, "accountSid");

  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={connection === undefined ? ask : undefined}
      runLabel="Save the Twilio account"
      runBusy={run.action.busy}
      outcome={
        <ActionOutcome
          owner={{ track: step.definition.track, rooftopId: step.rooftopId, view: step.view }}
          outcome={run.action.outcome}
          onShown={run.action.shown}
          tracks={onboardingTabs.texting}
          hasFieldErrors={sidRefused}
          doneText="The dealer's Twilio account was saved. Enter its keys next."
        />
      }
    >
      {connection === undefined ? (
        !readOnly && (
          <form
            noValidate
            autoComplete="off"
            aria-label="Twilio account"
            className={styles.inputs}
            onSubmit={(event) => {
              event.preventDefault();
              ask();
            }}
          >
            <Field
              label="Account SID"
              required
              help="The dealer's Twilio Account SID, from their Twilio console. It is not a secret."
              error={errors.accountSid?.message ?? (sidRefused ? "Enter the Account SID: letters and digits only, as shown in the dealer's Twilio console." : undefined)}
            >
              <TextInput autoComplete="off" spellCheck={false} {...register("accountSid")} />
            </Field>
            <Checkbox label={stopReplyLabel} {...register("stopReplies")} />
            <ul className={styles.facts}>
              <li>Ticked: {stopReplyOn} Tick it only if Twilio's own STOP replies are switched on in the dealer's account (they usually are).</li>
              <li>{tickedWrongly}</li>
              <li>{untickedWrongly}</li>
            </ul>
          </form>
        )
      ) : (
        <>
          {savedByOther && (
            <p className={styles.line} role="status">
              Someone else saved the dealer's Twilio account while you were typing. What you typed was not saved; the saved account is shown here.
            </p>
          )}
          <ul className={styles.facts}>
            <li>Account SID: {accountSid ?? "(not readable)"}</li>
            <li>STOP replies: {stopReplyWords(connection.providerHandlesStopReply)}</li>
          </ul>
          {!readOnly && (
            <div className={styles.actions}>
              <Button
                variant="secondary"
                onClick={() => {
                  setChanging("stop");
                }}
              >
                Change the STOP setting
              </Button>
              {connection.secretVersion === 0 && connection.status === "Draft" && (
                <Button
                  variant="secondary"
                  onClick={() => {
                    setChanging("disable");
                  }}
                >
                  Use a different Account SID
                </Button>
              )}
            </div>
          )}
        </>
      )}
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={`Save ${pendingSid} as ${dealerName}'s own Twilio account?`}
          confirmLabel="Save the Twilio account"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>
            From then on {dealerName}'s texting is set up in its own Twilio account. Nothing is created or changed in that account by this step.
          </p>
          <p className={styles.line}>It is not used for texts until its keys are accepted and staff switch it on.</p>
          <p className={styles.line}>STOP replies: {run.pending.values.stopReplies ? stopReplyOn : stopReplyOff}</p>
        </ConfirmActionDialog>
      )}
      {changing === "stop" && connection !== undefined && (
        <ConnectionChangeDialog
          tenantId={tenantId}
          connection={connection}
          title="Change the STOP setting?"
          confirmLabel="Change the setting"
          explain={(c) => {
            const next = c.providerHandlesStopReply !== true;
            return (
              <>
                <p className={styles.line}>Now: {stopReplyWords(c.providerHandlesStopReply)}</p>
                <p className={styles.line}>After the change: {stopReplyWords(next)}</p>
                <p className={styles.line}>{next ? tickedWrongly : untickedWrongly}</p>
                <p className={styles.line}>The next STOP confirmation follows the new setting.</p>
              </>
            );
          }}
          reasonHelp="For example, whether the dealer's Twilio account has its own STOP replies switched on. It is kept with your name and the old and new setting."
          send={(api, change) =>
            api.POST("/ops/tenants/{tenantId}/connections/{connectionId}/stop-reply", {
              params: { path: { tenantId, connectionId: change.connection.id }, header: change.header },
              body: { providerHandlesStopReply: change.connection.providerHandlesStopReply !== true, reason: change.reason },
            })
          }
          doneMessage="The STOP setting was changed."
          onClose={() => {
            setChanging(undefined);
          }}
          onDone={() => {
            setChanging(undefined);
          }}
        />
      )}
      {changing === "disable" && connection !== undefined && (
        <ConnectionChangeDialog
          tenantId={tenantId}
          connection={connection}
          title="Use a different Account SID?"
          confirmLabel="Switch this one off"
          tone="danger"
          explain={(c) => (
            <>
              <p className={styles.line}>
                The connection to {configValue(c, "accountSid") ?? "this account"} is switched off (this console does not switch it back on), and you
                can enter another Account SID.
              </p>
              <p className={styles.line}>Nothing is changed in the dealer's Twilio account.</p>
            </>
          )}
          reasonHelp="For example, that the Account SID was mistyped. It is kept in the dealer's history with your name."
          allowed={(c) =>
            c.secretVersion === 0 && c.status === "Draft"
              ? undefined
              : "Keys are now stored for this connection (or it is switched on), so its Account SID can no longer be swapped here."
          }
          send={(api, change) =>
            api.POST("/ops/tenants/{tenantId}/connections/{connectionId}/status", {
              params: { path: { tenantId, connectionId: change.connection.id }, header: change.header },
              body: { status: "Disabled", reason: change.reason },
            })
          }
          doneMessage="The connection was switched off. Enter the right Account SID."
          expect={{ key: stepKey(step.definition.track, step.rooftopId, step.definition.id), words: "Not started" }}
          onClose={() => {
            setChanging(undefined);
          }}
          onDone={() => {
            setChanging(undefined);
            setFocusSid((n) => n + 1);
          }}
        />
      )}
    </StepPanel>
  );
}
