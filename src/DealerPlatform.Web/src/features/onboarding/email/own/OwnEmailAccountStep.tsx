import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";
import { Banner, Button, Field, Select } from "../../../../ui";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { stepKey } from "../../onboardingModel";
import { configValue } from "../../onboardingStatus";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { ConnectionChangeDialog } from "../../texting/own/ConnectionChangeDialog";
import { useStepRun } from "../../texting/useStepRun";
import { freshRead } from "../../useProvisioningAction";
import type { Connection } from "../../types";
import { connectionsKey } from "../../useOnboarding";
import { dealerEmailConnection } from "../emailState";
import type { EmailStepProps } from "../stepProps";

const regionSchema = z.object({
  region: z.enum(["", "no", "yes", "unsure"]).refine((value) => value !== "", { error: "Choose an answer." }),
});
type RegionValues = z.input<typeof regionSchema>;

/**
 * Bring-your-own "SendGrid account": the dealer's own SendGrid account as a dealer-owned email connection (`createConnection`,
 * `{provider: "SendGrid", channel: "Email", ownership: "Dealer", config: {region: "Global"}}`). EU-region accounts are not supported,
 * so staff answer whether the account is in the EU region first: "Yes" (or not knowing) creates nothing and says why; "No" creates a
 * Draft connection after a confirmation (nothing at SendGrid). A first run reads the connections again and sends nothing when one
 * exists (the create is not idempotent); the answer's one-time webhook key is dropped unread. Once it exists, and only while no key is
 * stored and it is not switched on, "Use a different SendGrid account" switches it off with a reason (version pinned as it opens).
 */
export function OwnEmailAccountStep({ tenantId, dealerName, step, ready, onRefresh, readOnly }: EmailStepProps) {
  const queryClient = useQueryClient();
  const connection = dealerEmailConnection(ready.connections);
  const {
    register,
    handleSubmit,
    setFocus,
    reset,
    formState: { errors, isDirty },
  } = useForm<RegionValues>({ resolver: zodResolver(regionSchema), defaultValues: { region: "" } });
  const [stopped, setStopped] = useState<"yes" | "unsure" | undefined>(undefined);
  const stopRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (stopped !== undefined) stopRef.current?.focus();
  }, [stopped]);
  const run = useStepRun({
    tenantId,
    step,
    send: async (api) => {
      const { error, response } = await api.POST("/ops/tenants/{tenantId}/connections", {
        params: { path: { tenantId } },
        body: { rooftopId: null, provider: "SendGrid", channel: "Email", ownership: "Dealer", config: { region: "Global" } },
      });
      // The answer carries the connection's webhook key, shown once: not needed here, so it is not kept anywhere.
      return { data: response.ok ? { status: "Done" } : undefined, error, response };
    },
    alsoRefresh: [connectionsKey(tenantId)],
    alreadyDone: async () => {
      // Only a fresh, successful read tells whether it was made meanwhile (a failed or cancelled one leaves old data): else nothing is
      // created.
      if (!(await freshRead(queryClient, connectionsKey(tenantId)))) return "unread";
      return dealerEmailConnection(queryClient.getQueryData<Connection[]>(connectionsKey(tenantId)) ?? []) !== undefined;
    },
  });
  const [changing, setChanging] = useState(false);
  const [openedEmpty] = useState(connection === undefined);
  const savedByOther = openedEmpty && connection !== undefined && isDirty && run.action.outcome === undefined;
  const [focusForm, setFocusForm] = useState(0);
  useEffect(() => {
    if (focusForm === 0) return;
    const timer = setTimeout(() => {
      setFocus("region");
    }, 0);
    return () => {
      clearTimeout(timer);
    };
  }, [focusForm, setFocus]);
  const ask = () => {
    void handleSubmit((values) => {
      if (values.region === "no") {
        setStopped(undefined);
        run.ask(values);
      } else {
        setStopped(values.region === "yes" ? "yes" : "unsure");
      }
    })();
  };
  const accountRef = configValue(connection, "verifiedAccountRef");
  // The region as stored (none means global, as the server reads it); anything else cannot be connected.
  const region = configValue(connection, "region");
  const unsupportedRegion = region === undefined || region.toLowerCase() === "global" ? undefined : region;

  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={connection === undefined ? ask : undefined}
      runLabel="Save the SendGrid account"
      runBusy={run.action.busy}
      outcome={
        <ActionOutcome
          owner={{ track: step.definition.track, rooftopId: step.rooftopId, view: step.view }}
          outcome={run.action.outcome}
          onShown={run.action.shown}
          tracks={onboardingTabs.email}
          doneText="The dealer's SendGrid account was saved. Enter its API key next."
        />
      }
    >
      {connection === undefined ? (
        !readOnly && (
          <form
            noValidate
            autoComplete="off"
            aria-label="SendGrid account"
            className={styles.inputs}
            onSubmit={(event) => {
              event.preventDefault();
              ask();
            }}
          >
            <p className={styles.line}>
              SendGrid accounts in the EU region are not supported yet. Ask the dealer whether their SendGrid account is in the EU region before you
              go on.
            </p>
            <Field label="Is the dealer's SendGrid account in the EU region?" required error={errors.region?.message}>
              <Select
                {...register("region", {
                  onChange: () => {
                    setStopped(undefined);
                  },
                })}
              >
                <option value="">Choose an answer</option>
                <option value="no">No, it is not in the EU region</option>
                <option value="yes">Yes, it is in the EU region</option>
                <option value="unsure">We do not know yet</option>
              </Select>
            </Field>
            {stopped !== undefined && (
              <div ref={stopRef} tabIndex={-1} className={styles.bannerWrap}>
                <Banner tone="warn" title="Nothing was saved.">
                  <p className={styles.line}>
                    {stopped === "yes"
                      ? "EU-region SendGrid accounts are not supported yet. Tell the dealer, and stop here."
                      : "Ask the dealer first: EU-region SendGrid accounts are not supported yet."}
                  </p>
                </Banner>
              </div>
            )}
          </form>
        )
      ) : (
        <>
          {savedByOther && (
            <p className={styles.line} role="status">
              Someone else saved the dealer's SendGrid account while you were answering. Nothing you chose was saved; the saved account is shown here.
            </p>
          )}
          {unsupportedRegion !== undefined && (
            <Banner tone="warn" live={false} title={`This connection is set to the ${unsupportedRegion} region, which is not supported yet.`}>
              <p className={styles.line}>
                Connecting it will be refused (sendgrid-region-not-supported).{" "}
                {connection.secretVersion === 0 && connection.status === "Draft"
                  ? "Switch it off with \"Use a different SendGrid account\" and save the account again, once the dealer confirms the region."
                  : "Ask engineering to change it."}
              </p>
            </Banner>
          )}
          <ul className={styles.facts}>
            <li>Region: {unsupportedRegion === undefined ? "global (not the EU region)" : unsupportedRegion}</li>
            <li>{accountRef === undefined ? "SendGrid account: named once its API key is accepted" : `SendGrid account id: ${accountRef}`}</li>
          </ul>
          {!readOnly && connection.secretVersion === 0 && connection.status === "Draft" && (
            <div className={styles.actions}>
              <Button
                variant="secondary"
                onClick={() => {
                  setChanging(true);
                }}
              >
                Use a different SendGrid account
              </Button>
            </div>
          )}
        </>
      )}
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={`Save ${dealerName}'s own SendGrid account?`}
          confirmLabel="Save the SendGrid account"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>
            From then on {dealerName}'s email is set up in its own SendGrid account (bring-your-own). Nothing is created or changed in that account by
            this step.
          </p>
          <p className={styles.line}>It is not used for email until its API key is accepted and staff switch it on.</p>
          <p className={styles.line}>Region: global (not the EU region), as you confirmed.</p>
        </ConfirmActionDialog>
      )}
      {changing && connection !== undefined && (
        <ConnectionChangeDialog
          tenantId={tenantId}
          connection={connection}
          title="Use a different SendGrid account?"
          confirmLabel="Switch this one off"
          tone="danger"
          explain={() => (
            <>
              <p className={styles.line}>
                This connection is switched off (this console does not switch it back on), and you can save the dealer's SendGrid account again.
              </p>
              <p className={styles.line}>Nothing is changed in the dealer's SendGrid account.</p>
            </>
          )}
          reasonHelp="For example, that the dealer gave the wrong account. It is kept in the dealer's history with your name."
          allowed={(c) =>
            c.secretVersion === 0 && c.status === "Draft"
              ? undefined
              : "A key is now stored for this connection (or it is switched on), so the account can no longer be swapped here."
          }
          send={(api, change) =>
            api.POST("/ops/tenants/{tenantId}/connections/{connectionId}/status", {
              params: { path: { tenantId, connectionId: change.connection.id }, header: change.header },
              body: { status: "Disabled", reason: change.reason },
            })
          }
          doneMessage="The connection was switched off. Save the dealer's SendGrid account again."
          expect={{ key: stepKey(step.definition.track, step.rooftopId, step.definition.id), words: "Not started" }}
          onClose={() => {
            setChanging(false);
          }}
          onDone={() => {
            setChanging(false);
            reset({ region: "" });
            setFocusForm((n) => n + 1);
          }}
        />
      )}
    </StepPanel>
  );
}
