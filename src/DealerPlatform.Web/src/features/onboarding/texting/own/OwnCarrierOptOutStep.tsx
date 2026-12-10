import { Button } from "../../../../ui";
import styles from "../../Onboarding.module.css";
import { dealerConnectionOf } from "../../onboardingStatus";
import { StepPanel } from "../../StepPanel";
import { useWizard } from "../../wizardContext";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { stopReplyWords } from "./stopReply";

/**
 * "Carrier opt-out" for a dealer's own Twilio account (manual; `setOnboardingStep` `SmsBrand/carrier-optout` Done with a reason): done
 * once either the dealer has switched off Twilio's own STOP replies in their account, or the connection is set so that Twilio answers
 * STOP and DealerDynamo does not. The connection's setting is shown and changed on the Twilio account step.
 */
export function OwnCarrierOptOutStep({ tenantId, step, ready, onRefresh, readOnly, unitName, blockedBy }: TextingStepProps) {
  const wizard = useWizard();
  const connection = dealerConnectionOf(ready.connections, step.rooftopId);
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      manual={{
        tenantId,
        unavailable: blockedWords(blockedBy),
        reasonHelp: "Say which is true: the dealer switched off Twilio's own STOP replies, or the connection lets Twilio answer STOP.",
        confirmation: (
          <p className={styles.line}>
            Marking this done confirms that {unitName} will not answer STOP twice: either the dealer has switched off Twilio's own STOP replies in
            their account, or the connection is set so that Twilio answers STOP and DealerDynamo does not.
          </p>
        ),
      }}
    >
      <p className={styles.line}>Mark this done once one of these is true:</p>
      <ol className={styles.facts}>
        <li>The dealer has switched off Twilio's own STOP replies (opt-out handling) in their Twilio account, and DealerDynamo answers STOP.</li>
        <li>Twilio keeps answering STOP itself, and the connection is set so DealerDynamo does not answer too.</li>
      </ol>
      <p className={styles.line}>
        The connection's setting now: {connection === undefined ? "there is no connection to the dealer's Twilio account yet." : stopReplyWords(connection.providerHandlesStopReply)}
      </p>
      {!readOnly && wizard !== undefined && connection !== undefined && (
        <div className={styles.actions}>
          <Button
            variant="link"
            onClick={() => {
              wizard.select("own-account");
            }}
          >
            Change it on the Twilio account step
          </Button>
        </div>
      )}
    </StepPanel>
  );
}
