import { useQueryClient } from "@tanstack/react-query";
import { ActionOutcome } from "../../ActionOutcome";
import { connectionStatus } from "../../onboardingStatus";
import type { Connection } from "../../types";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { connectionsKey } from "../../useOnboarding";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { freshRead } from "../../useProvisioningAction";
import { useStepRun } from "../useStepRun";

/**
 * "Twilio account" (`provisionSmsSubaccount`, `{rooftopId}`): creates the brand unit's Twilio account and its connection. Its status
 * is the unit's DealerDynamo-managed Twilio connection. No action once a connection exists (running it again would return the same
 * one; a switched-off one is switched on elsewhere, never replaced by running this again). For a store, the confirmation says that the
 * store stops texting through the group from then on.
 */
export function TwilioAccountStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, unitName, blockedBy }: TextingStepProps) {
  const rooftopId = step.rooftopId;
  const queryClient = useQueryClient();
  const run = useStepRun({
    tenantId,
    step,
    send: (api) => api.POST("/ops/tenants/{tenantId}/onboarding/sms/subaccount", { params: { path: { tenantId } }, body: { rooftopId } }),
    alsoRefresh: [connectionsKey(tenantId)],
    // Someone else may have created it meanwhile: the connections are read again just before sending.
    alreadyDone: async () => {
      // Only a fresh, successful read tells whether it was made meanwhile (a failed or cancelled one leaves old data): else nothing is
      // created.
      if (!(await freshRead(queryClient, connectionsKey(tenantId)))) return "unread";
      const connections = queryClient.getQueryData<Connection[]>(connectionsKey(tenantId)) ?? [];
      return connectionStatus(connections, rooftopId).state !== "notStarted";
    },
  });
  const exists = step.status.state !== "notStarted";
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        exists
          ? undefined
          : () => {
              run.ask(null);
            }
      }
      runLabel="Create the Twilio account"
      runBusy={run.action.busy}
      runUnavailable={exists ? undefined : blockedWords(blockedBy)}
      outcome={<ActionOutcome owner={{ track: step.definition.track, rooftopId: step.rooftopId, view: step.view }} outcome={run.action.outcome} onShown={run.action.shown} tracks={onboardingTabs.texting} doneText="The Twilio account was created." />}
    >
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={rooftopId === null ? `Create a Twilio account for ${dealerName}?` : `Create a Twilio account for ${unitName}?`}
          confirmLabel="Create the account"
          tone={rooftopId === null ? "primary" : "danger"}
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>
            DealerDynamo creates a Twilio account for {rooftopId === null ? dealerName : unitName} under its own Twilio account. Texting cannot start
            without it.
          </p>
          {rooftopId !== null && (
            <p className={styles.line}>
              From now on {unitName} stops texting through the group. It sends no texts until its own registration and its own phone number are
              done.
            </p>
          )}
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
