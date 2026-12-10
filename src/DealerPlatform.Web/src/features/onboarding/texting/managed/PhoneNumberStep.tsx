import { zodResolver } from "@hookform/resolvers/zod";
import { useForm } from "react-hook-form";
import { Field, TextInput } from "../../../../ui";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { formatPhone, numberSchema, type NumberValues } from "../forms";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { useStepRun } from "../useStepRun";

/**
 * "Phone number" (`provisionSmsNumber`, `{rooftopId, areaCode?}`): buys a local number for the store (in the area code, when given)
 * and makes it the store's sender. Once done there is no action (running it again would buy another number). The number is in the
 * purchase's answer only: the success message shows it; after a reload the step says a number has been bought (the onboarding gives
 * only Twilio's id for it).
 */
export function PhoneNumberStep({ tenantId, step, ready, onRefresh, readOnly, unitName, blockedBy, unavailable }: TextingStepProps) {
  const rooftopId = step.rooftopId;
  const {
    register,
    handleSubmit,
    formState: { errors },
  } = useForm<NumberValues>({ resolver: zodResolver(numberSchema), defaultValues: { areaCode: "" } });
  const run = useStepRun({
    tenantId,
    step,
    send: (api, values: NumberValues) => {
      const areaCode = values.areaCode.trim();
      return api.POST("/ops/tenants/{tenantId}/onboarding/sms/number", {
        params: { path: { tenantId } },
        body: { rooftopId, ...(areaCode === "" ? {} : { areaCode }) },
      });
    },
  });
  const done = step.status.state === "done";
  const outcome = run.action.outcome?.outcome;
  const bought = outcome?.kind === "done" && outcome.data !== undefined && typeof outcome.data === "object" && outcome.data !== null && "number" in outcome.data ? outcome.data.number : undefined;
  const refusal = outcome?.kind === "refused" ? outcome : undefined;
  const areaRefused = refusal?.fieldErrors?.["areaCode"] !== undefined;
  const pendingArea = run.pending?.values.areaCode.trim() ?? "";
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        done
          ? undefined
          : () => {
              void handleSubmit((values) => {
                run.ask(values);
              })();
            }
      }
      runLabel="Buy a phone number"
      runBusy={run.action.busy}
      runUnavailable={done ? undefined : (unavailable ?? blockedWords(blockedBy))}
      outcome={
        <ActionOutcome
          outcome={run.action.outcome}
          owner={{ track: step.definition.track, rooftopId, view: step.view }}
          onShown={run.action.shown}
          tracks={onboardingTabs.texting}
          hasFieldErrors={areaRefused}
          doneText={typeof bought === "string" ? `A number was bought for ${unitName}: ${formatPhone(bought)}.` : `A number was bought for ${unitName}.`}
        />
      }
    >
      {done && <p className={styles.line}>A number has been bought for {unitName}.</p>}
      {!done && !readOnly && (
        <form
          noValidate
          className={styles.inputs}
          aria-label="Phone number"
          onSubmit={(event) => {
            event.preventDefault();
          }}
        >
          <Field
            label="Area code"
            help="Optional. Three digits, for example 212. Leave it empty for any local number."
            error={errors.areaCode?.message ?? (areaRefused ? "Enter three digits, the first from 2 to 9, or leave it empty." : undefined)}
          >
            <TextInput inputMode="numeric" autoComplete="off" {...register("areaCode")} />
          </Field>
        </form>
      )}
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={`Buy a phone number for ${unitName}?`}
          confirmLabel="Buy the number"
          tone="danger"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>
            DealerDynamo buys a local phone number{pendingArea === "" ? "" : ` in area code ${pendingArea}`} from Twilio for {unitName}, and the store texts
            from it.
          </p>
          <p className={styles.line}>Twilio charges for this every month. The number cannot be released here.</p>
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
