import { useState } from "react";
import { ActionOutcome } from "../ActionOutcome";
import { ConfirmActionDialog } from "../ConfirmActionDialog";
import styles from "../Onboarding.module.css";
import { serverStep, unitOf } from "../onboardingModel";
import { onboardingTabs } from "../stepCatalog";
import { StepPanel } from "../StepPanel";
import { useStepRun } from "../texting/useStepRun";
import { DomainRecords } from "./DomainRecords";
import { dmarcStateOf, requestedDomain } from "./emailState";
import { blockedWords, type EmailStepProps } from "./stepProps";
import { verifyConsequence } from "./wording";

/**
 * "Verify the dealer's domain" / "Verify the store's domain" (`verifyEmailOwnDomain`, `{rooftopId?}`): SendGrid checks the DNS records,
 * then DealerDynamo the DMARC record; when both are found the domain is verified and in use at once (the unit's `live` step too). Not a
 * waiting step: a refusal leaves the server's state (records not found, DMARC missing or not answered) with its reason, and nothing
 * checks again by itself. The first check is confirmed, because of what a success does at once (`verifyConsequence`); after that
 * "Check now" runs the same check without a confirmation (it never takes a verified domain down). One check at a time; the records
 * table is read again after each check.
 */
export function DomainVerifyStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, unitName, blockedBy, mode }: EmailStepProps) {
  const rooftopId = step.rooftopId;
  const isGroup = rooftopId === null;
  const domain = requestedDomain(ready.tracks, rooftopId);
  const run = useStepRun({
    tenantId,
    step,
    send: (api) => api.POST("/ops/tenants/{tenantId}/onboarding/email/own-domain/verify", { params: { path: { tenantId } }, body: { rooftopId } }),
  });
  const [checks, setChecks] = useState(0);
  const state = step.status.state;
  const checkedBefore = step.view?.id != null;
  const done = state === "done";
  const dealerLive = serverStep(unitOf(ready.tracks, "EmailGroup", null), "live")?.status === "Done";
  const check = async () => {
    await run.action.run(null);
    setChecks((n) => n + 1);
  };
  const confirm = async () => {
    await run.confirm();
    setChecks((n) => n + 1);
  };
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        done
          ? undefined
          : checkedBefore
            ? () => void check()
            : () => {
                run.ask(null);
              }
      }
      runLabel={checkedBefore ? "Check now" : "Verify the domain"}
      runBusy={run.action.busy}
      runUnavailable={domain === undefined ? blockedWords(blockedBy) : undefined}
      outcome={
        <ActionOutcome
          owner={{ track: step.definition.track, rooftopId, view: step.view }}
          outcome={run.action.outcome}
          onShown={run.action.shown}
          tracks={onboardingTabs.email}
          doneText={`The domain is verified and in use for ${isGroup ? `${unitName}'s stores` : unitName}.`}
        />
      }
    >
      {domain !== undefined && (
        <>
          <p className={styles.line}>Domain: {domain}</p>
          {!done && (
            <p className={styles.line}>
              DealerDynamo does not check again by itself. Press {checkedBefore ? "Check now" : "Verify the domain"} once the dealer has published
              every record below, including the DMARC record.
            </p>
          )}
          <DomainRecords
            tenantId={tenantId}
            rooftopId={rooftopId}
            domain={domain}
            dmarc={dmarcStateOf(step.view)}
            readOnly={readOnly}
            reload={checks}
          />
        </>
      )}
      {run.pending !== undefined && domain !== undefined && (
        <ConfirmActionDialog
          title={`Verify ${domain} for ${isGroup ? dealerName : unitName}?`}
          confirmLabel="Verify the domain"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void confirm()}
        >
          <p className={styles.line}>SendGrid checks that the dealer has published the DNS records, then DealerDynamo checks the DMARC record.</p>
          {verifyConsequence({ mode, unit: isGroup ? dealerName : unitName, domain, isGroup, dealerLive }).map((line) => (
            <p key={line} className={styles.line}>
              {line}
            </p>
          ))}
          <p className={styles.line}>If something is not found yet, nothing changes and this step says what is missing.</p>
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
