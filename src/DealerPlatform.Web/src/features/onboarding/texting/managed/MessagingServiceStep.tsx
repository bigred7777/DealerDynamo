import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { useStepRun } from "../useStepRun";

/**
 * "Messaging service" (`provisionSmsMessagingService`, `{rooftopId}`): points the brand unit's messaging service at the CRM. Once
 * done, the only action is "Run again" while it shows `webhook-update-failed` (Twilio did not take the new reply address; it must be
 * run again within 7 days). A re-run is deliberate, so it does not check whether someone else got there first.
 */
export function MessagingServiceStep({ tenantId, step, ready, onRefresh, readOnly, unitName, blockedBy }: TextingStepProps) {
  const rooftopId = step.rooftopId;
  const run = useStepRun({
    tenantId,
    step,
    send: (api) =>
      api.POST("/ops/tenants/{tenantId}/onboarding/sms/messaging-service", { params: { path: { tenantId } }, body: { rooftopId } }),
  });
  const rerun = step.status.state === "done" && step.status.code === "webhook-update-failed";
  const firstRun = step.status.state !== "done" && step.status.state !== "waiting";
  const canRun = rerun || firstRun;
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        canRun
          ? () => {
              run.ask(null, rerun);
            }
          : undefined
      }
      runLabel={rerun ? "Run again" : "Set up the messaging service"}
      runBusy={run.action.busy}
      runUnavailable={firstRun ? blockedWords(blockedBy) : undefined}
      outcome={<ActionOutcome owner={{ track: step.definition.track, rooftopId: step.rooftopId, view: step.view }} outcome={run.action.outcome} onShown={run.action.shown} tracks={onboardingTabs.texting} doneText="The messaging service is set up." />}
    >
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={rerun ? "Run the messaging service step again?" : `Set up the messaging service of ${unitName}?`}
          confirmLabel={rerun ? "Run again" : "Set up the service"}
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          {rerun ? (
            <p className={styles.line}>This gives Twilio a new reply address for the dealer's texts. If Twilio refuses it again, the old one stays in use.</p>
          ) : (
            <p className={styles.line}>
              DealerDynamo points the dealer's Twilio messaging service at the CRM, so replies, delivery reports and opt-outs arrive here.
            </p>
          )}
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
