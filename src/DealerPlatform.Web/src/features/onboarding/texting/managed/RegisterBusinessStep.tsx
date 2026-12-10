import { useState } from "react";
import { Field, Select } from "../../../../ui";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { useStepReadOnly } from "../../stepReadOnly";
import { businessTypes } from "../forms";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { useStepRun } from "../useStepRun";

function BusinessTypeField({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  const readOnly = useStepReadOnly();
  if (readOnly) return <p className={styles.line}>Business type: {value}</p>;
  return (
    <Field label="Business type" help="As registered with the tax authorities.">
      <Select
        value={value}
        onChange={(event) => {
          onChange(event.target.value);
        }}
      >
        {businessTypes.map((type) => (
          <option key={type} value={type}>
            {type}
          </option>
        ))}
      </Select>
    </Field>
  );
}

/**
 * "Register business" (`provisionSmsBusinessProfile`, `{rooftopId, businessType, address: null, contact: null}`): sends the saved
 * business details to Twilio for review (the generated body type requires `address` and `contact`; null sends no new details, so the
 * saved ones are used). No action while Twilio reviews them or once approved.
 */
export function RegisterBusinessStep({ tenantId, step, ready, onRefresh, readOnly, unitName, blockedBy }: TextingStepProps) {
  const rooftopId = step.rooftopId;
  const [businessType, setBusinessType] = useState(businessTypes[0] ?? "");
  const run = useStepRun({
    tenantId,
    step,
    send: (api, type: string) =>
      api.POST("/ops/tenants/{tenantId}/onboarding/sms/business-profile", {
        params: { path: { tenantId } },
        body: { rooftopId, businessType: type, address: null, contact: null },
      }),
  });
  const state = step.status.state;
  const canRun = state !== "done" && state !== "waiting";
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        canRun
          ? () => {
              run.ask(businessType);
            }
          : undefined
      }
      runLabel="Send for review"
      runBusy={run.action.busy}
      runUnavailable={canRun ? blockedWords(blockedBy) : undefined}
      outcome={
        <ActionOutcome
          outcome={run.action.outcome}
          owner={{ track: step.definition.track, rooftopId: step.rooftopId, view: step.view }}
          onShown={run.action.shown}
          tracks={onboardingTabs.texting}
          doneText="The business details were sent to Twilio for review."
        />
      }
    >
      {canRun && <BusinessTypeField value={businessType} onChange={setBusinessType} />}
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={`Send the business details of ${unitName} to Twilio?`}
          confirmLabel="Send for review"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>The legal name, tax ID, address and contact saved here go to Twilio, which reviews them.</p>
          <p className={styles.line}>
            While Twilio reviews them, and after it approves them, they cannot be replaced here. Changing approved details needs engineering.
          </p>
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
