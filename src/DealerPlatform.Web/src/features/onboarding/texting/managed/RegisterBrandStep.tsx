import { zodResolver } from "@hookform/resolvers/zod";
import { useForm, useWatch } from "react-hook-form";
import { Field, Select, TextInput } from "../../../../ui";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { brandSchema, companyTypes, type BrandValues } from "../forms";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { useStepRun } from "../useStepRun";

/**
 * "Register brand" (`provisionSmsBrand`, `{rooftopId, companyType, stockExchange?, stockTicker?}`): registers the brand with the
 * carriers' registry. A public company also needs its stock exchange and ticker (and its contact gets an email to answer). No action
 * while the registry reviews it or once approved.
 */
export function RegisterBrandStep({ tenantId, step, ready, onRefresh, readOnly, unitName, blockedBy }: TextingStepProps) {
  const rooftopId = step.rooftopId;
  const {
    register,
    handleSubmit,
    control,
    formState: { errors },
  } = useForm<BrandValues>({ resolver: zodResolver(brandSchema), defaultValues: { companyType: "private", stockExchange: "", stockTicker: "" } });
  const companyType = useWatch({ control, name: "companyType" });
  const run = useStepRun({
    tenantId,
    step,
    send: (api, values: BrandValues) =>
      api.POST("/ops/tenants/{tenantId}/onboarding/sms/brand", {
        params: { path: { tenantId } },
        body:
          values.companyType === "public"
            ? { rooftopId, companyType: values.companyType, stockExchange: values.stockExchange.trim(), stockTicker: values.stockTicker.trim() }
            : { rooftopId, companyType: values.companyType },
      }),
  });
  const state = step.status.state;
  const canRun = state !== "done" && state !== "waiting";
  const fieldErrors = run.action.outcome?.outcome.kind === "refused" ? run.action.outcome.outcome.fieldErrors : undefined;
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        canRun
          ? () => {
              void handleSubmit((values) => {
                run.ask(values);
              })();
            }
          : undefined
      }
      runLabel="Register the brand"
      runBusy={run.action.busy}
      runUnavailable={canRun ? blockedWords(blockedBy) : undefined}
      outcome={
        <ActionOutcome
          outcome={run.action.outcome}
          owner={{ track: step.definition.track, rooftopId: step.rooftopId, view: step.view }}
          onShown={run.action.shown}
          tracks={onboardingTabs.texting}
          hasFieldErrors={fieldErrors !== undefined}
          doneText="The brand was sent to the carriers' registry."
        />
      }
    >
      {canRun && !readOnly && (
        <form
          noValidate
          className={styles.inputs}
          onSubmit={(event) => {
            event.preventDefault();
          }}
        >
          <Field label="Company type" error={errors.companyType?.message}>
            <Select {...register("companyType")}>
              {companyTypes.map((type) => (
                <option key={type.value} value={type.value}>
                  {type.label}
                </option>
              ))}
            </Select>
          </Field>
          {companyType === "public" && (
            <>
              <Field label="Stock exchange" required help="As Twilio lists it, for example NASDAQ or NYSE." error={errors.stockExchange?.message ?? (fieldErrors?.["stockExchange"] === undefined ? undefined : "Check the stock exchange.")}>
                <TextInput {...register("stockExchange")} />
              </Field>
              <Field label="Stock ticker" required error={errors.stockTicker?.message ?? (fieldErrors?.["stockTicker"] === undefined ? undefined : "Check the stock ticker.")}>
                <TextInput {...register("stockTicker")} />
              </Field>
              <p className={styles.muted}>For a public company, the contact person gets an email from the registry that they must answer.</p>
            </>
          )}
        </form>
      )}
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={`Register the brand of ${unitName} with the carriers?`}
          confirmLabel="Register the brand"
          tone="danger"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>This registers the brand with the carriers' texting registry, using the approved business details.</p>
          <p className={styles.line}>Twilio charges for this. It cannot be withdrawn here.</p>
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
