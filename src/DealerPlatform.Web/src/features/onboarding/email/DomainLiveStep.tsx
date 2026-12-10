import styles from "../Onboarding.module.css";
import { StepPanel } from "../StepPanel";
import { requestedDomain } from "./emailState";
import type { EmailStepProps } from "./stepProps";

/**
 * "Dealer's domain in use" / "Store's domain in use": completed by DealerDynamo at the moment the domain is verified (the verify step
 * marks it done with it). Nothing to run or mark here; it says where the unit's email is sent from.
 */
export function DomainLiveStep({ step, ready, onRefresh, readOnly, unitName }: EmailStepProps) {
  const domain = requestedDomain(ready.tracks, step.rooftopId);
  const isGroup = step.rooftopId === null;
  return (
    <StepPanel step={step} lastRefreshed={ready.readAt} onRefresh={onRefresh} readOnly={readOnly}>
      <p className={styles.line}>
        {step.status.state === "done" && domain !== undefined
          ? isGroup
            ? `Email from stores of ${unitName} without a domain of their own uses ${domain} as its From address.`
            : `Email from ${unitName} uses ${domain} as its From address.`
          : "There is nothing to run here: this step is done at the moment the domain is verified."}
      </p>
    </StepPanel>
  );
}
