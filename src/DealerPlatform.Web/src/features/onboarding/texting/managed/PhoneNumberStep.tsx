import { zodResolver } from "@hookform/resolvers/zod";
import { useForm } from "react-hook-form";
import { Link } from "react-router";
import { paths } from "../../../../app/paths";
import { Field, TextInput } from "../../../../ui";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { brandUnitOf, serverStep, unitOf } from "../../onboardingModel";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { formatPhone, numberSchema, type NumberValues } from "../forms";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { useStepRun } from "../useStepRun";

/**
 * "Phone number" (`provisionSmsNumber`, `{rooftopId, areaCode?}`): buys a local number for the store (in the area code, when given)
 * and makes it the store's sender. The number is in the purchase's answer only: the success message shows it; after a reload the step
 * says a number has been bought and the ending of Twilio's id for it (all the onboarding gives).
 *
 * Once done, the only action is for a store that has moved to its own registration: "Buy this store's own number" (its own messaging
 * service needs a number of its own). The console cannot tell whether that number was already bought (a further number leaves the step
 * as it was, and senders are not in the API), so it is offered with a confirmation that says it buys an additional number and should
 * be done once. It is guarded by single-flight, the dealer's server-side lock and the store's number limit (`sms.numbersPerRooftop`:
 * `numbers-per-rooftop-exceeded`, pointed to Contract limits); there is no "already under way" check, since the step is already Done.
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
  const ownUnit = rooftopId !== null && brandUnitOf(ready.tracks, rooftopId) === rooftopId;
  const ownServiceDone = ownUnit && serverStep(unitOf(ready.tracks, "SmsBrand", rooftopId), "messaging-service")?.status === "Done";
  const another = done && ownUnit;
  const canRun = !done || another;
  const outcome = run.action.outcome?.outcome;
  const data: unknown = outcome?.kind === "done" ? outcome.data : undefined;
  const bought = typeof data === "object" && data !== null && "number" in data && typeof data.number === "string" ? data.number : undefined;
  const refusal = outcome?.kind === "refused" ? outcome : undefined;
  const areaRefused = refusal?.fieldErrors?.["areaCode"] !== undefined;
  const pendingArea = run.pending?.values.areaCode.trim() ?? "";
  const twilioId = step.view?.providerRef ?? null;
  const ask = () => {
    void handleSubmit((values) => {
      run.ask(values, another);
    })();
  };
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={canRun ? ask : undefined}
      runLabel={another ? "Buy this store's own number" : "Buy a phone number"}
      runBusy={run.action.busy}
      runUnavailable={
        !canRun
          ? undefined
          : (unavailable ?? (another ? (ownServiceDone ? undefined : 'Finish "Messaging service" of the store\'s own registration first.') : blockedWords(blockedBy)))
      }
      outcome={
        <ActionOutcome
          outcome={run.action.outcome}
          owner={{ track: step.definition.track, rooftopId, view: step.view }}
          onShown={run.action.shown}
          tracks={onboardingTabs.texting}
          hasFieldErrors={areaRefused}
          doneText={
            // A store on its own registration: the console cannot tell later whether its own number was bought, so the success says it once.
            (bought === undefined ? `A number was bought for ${unitName}.` : `A number was bought for ${unitName}: ${formatPhone(bought)}.`) +
            (ownUnit ? " Do not buy it again." : "")
          }
        />
      }
    >
      {done && (
        <p className={styles.line}>
          A number has been bought for {unitName}
          {twilioId === null || twilioId.length < 4 ? "." : ` (Twilio's id for it ends in ${twilioId.slice(-4)}).`}
        </p>
      )}
      {another && !readOnly && (
        <p className={styles.line}>
          {unitName} now texts under its own registration, whose messaging service needs a number of its own. Buy it once, after the store moved to
          its own registration.
        </p>
      )}
      {refusal?.code === "numbers-per-rooftop-exceeded" && (
        <p className={styles.line}>
          <Link to={paths.dealerLimits(tenantId)}>Raise the store's number limit in Contract limits</Link>
        </p>
      )}
      {canRun && !readOnly && (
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
          title={run.pending.rerun ? `Buy an additional number for ${unitName}?` : `Buy a phone number for ${unitName}?`}
          confirmLabel={run.pending.rerun ? "Buy the additional number" : "Buy the number"}
          tone="danger"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          {run.pending.rerun ? (
            <>
              <p className={styles.line}>
                This buys an additional local number{pendingArea === "" ? "" : ` in area code ${pendingArea}`} from Twilio for {unitName}, on its own
                registration's messaging service.
              </p>
              <p className={styles.line}>
                Twilio charges for it every month. Do this only once, after the store moved to its own registration: the console cannot tell whether
                that number was already bought. The number cannot be released here.
              </p>
            </>
          ) : (
            <>
              <p className={styles.line}>
                DealerDynamo buys a local phone number{pendingArea === "" ? "" : ` in area code ${pendingArea}`} from Twilio for {unitName}, and the
                store texts from it.
              </p>
              <p className={styles.line}>Twilio charges for this every month. The number cannot be released here.</p>
            </>
          )}
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
