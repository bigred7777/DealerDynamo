import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { useStepRun } from "../../texting/useStepRun";
import { connectionsKey } from "../../useOnboarding";
import type { EmailStepProps } from "../stepProps";

/**
 * Managed "SendGrid account" (`provisionEmailSubuser`): DealerDynamo's SendGrid account for the dealer and its sending key (never
 * shown). Confirmed; the first run checks that nobody got there first. Once done there is nothing to run again.
 */
export function SubuserStep({ tenantId, dealerName, step, ready, onRefresh, readOnly }: EmailStepProps) {
  const run = useStepRun({
    tenantId,
    step,
    send: (api) => api.POST("/ops/tenants/{tenantId}/onboarding/email/subuser", { params: { path: { tenantId } } }),
    alsoRefresh: [connectionsKey(tenantId)],
  });
  const canRun = step.status.state !== "done" && step.status.state !== "waiting";
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        canRun
          ? () => {
              run.ask(null);
            }
          : undefined
      }
      runLabel="Set up the SendGrid account"
      runBusy={run.action.busy}
      outcome={
        <ActionOutcome
          owner={{ track: step.definition.track, rooftopId: step.rooftopId, view: step.view }}
          outcome={run.action.outcome}
          onShown={run.action.shown}
          tracks={onboardingTabs.email}
          doneText="The SendGrid account is set up."
        />
      }
    >
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={`Set up a SendGrid account for ${dealerName}?`}
          confirmLabel="Set up the account"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>
            DealerDynamo creates a SendGrid account for {dealerName} under its own SendGrid account, with a key that can only send email. The key is
            stored by DealerDynamo and never shown.
          </p>
          <p className={styles.line}>No email is sent until the remaining steps are done.</p>
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
