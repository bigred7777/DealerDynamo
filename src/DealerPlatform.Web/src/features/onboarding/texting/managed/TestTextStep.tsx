import { zodResolver } from "@hookform/resolvers/zod";
import { useForm } from "react-hook-form";
import { describeReason } from "../../../../api/reasonCodes";
import { Field, TextInput } from "../../../../ui";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { formatPhone, testTextBody, testTextSchema, type TestTextValues } from "../forms";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { useStepRun } from "../useStepRun";

/**
 * "Test text" (`sendSmsTest`, `{rooftopId, to}`): a real text from the store's number to the phone typed here, which must be a
 * customer of this dealer who agreed to texts; it is not sent during the store's quiet hours. Every press sends another text, so every
 * send is confirmed; the first checks that no test is already on its way, "Send another test text" does not. A Suspended dealer sends
 * nothing, so the action is not offered and `tenant-inactive` is explained. The number typed stays in the form only (never in the
 * address, the query cache or a log; the action keeps no variables once done).
 */
export function TestTextStep({ tenantId, step, ready, onRefresh, readOnly, suspended, unitName, blockedBy }: TextingStepProps) {
  const rooftopId = step.rooftopId;
  const {
    register,
    handleSubmit,
    formState: { errors },
  } = useForm<TestTextValues>({ resolver: zodResolver(testTextSchema), defaultValues: { to: "" } });
  const run = useStepRun({
    tenantId,
    step,
    send: (api, values: TestTextValues) =>
      api.POST("/ops/tenants/{tenantId}/onboarding/sms/test-send", { params: { path: { tenantId } }, body: { rooftopId, to: values.to.trim() } }),
  });
  const state = step.status.state;
  const again = state === "done" || state === "waiting";
  const refusal = run.action.outcome?.outcome.kind === "refused" ? run.action.outcome.outcome : undefined;
  const toRefused = refusal?.fieldErrors?.["to"] !== undefined;
  const inactive = describeReason("tenant-inactive");
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={() => {
        void handleSubmit((values) => {
          run.ask(values, again);
        })();
      }}
      runLabel={again ? "Send another test text" : "Send a test text"}
      runBusy={run.action.busy}
      runUnavailable={
        suspended ? (
          <>
            <p className={styles.line}>{inactive.title}</p>
            <p className={styles.line}>{inactive.remedy}</p>
          </>
        ) : again ? undefined : (
          blockedWords(blockedBy)
        )
      }
      outcome={
        <ActionOutcome
          outcome={run.action.outcome}
          owner={{ track: step.definition.track, rooftopId, view: step.view }}
          onShown={run.action.shown}
          tracks={onboardingTabs.texting}
          hasFieldErrors={toRefused}
          doneText="The test text is on its way. This step is done when it is reported delivered."
        />
      }
    >
      {!readOnly && !suspended && (
        <form
          noValidate
          className={styles.inputs}
          aria-label="Test text"
          onSubmit={(event) => {
            event.preventDefault();
          }}
        >
          <p className={styles.line}>
            The test goes to a real phone. The number must belong to a customer of this dealer who has agreed to receive texts, for example a staff
            member added as a customer. It is not sent during the store's quiet hours.
          </p>
          <Field label="Phone number to text" required error={errors.to?.message ?? (toRefused ? "Enter a US phone number with its area code." : undefined)}>
            <TextInput type="tel" autoComplete="off" {...register("to")} />
          </Field>
        </form>
      )}
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={`Send a test text to ${formatPhone(run.pending.values.to.trim())}?`}
          confirmLabel="Send the test text"
          tone="danger"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>A real text goes to that phone now, from {unitName}'s number:</p>
          <blockquote className={styles.quote}>{testTextBody(unitName)}</blockquote>
          <p className={styles.line}>Each send is a new text.</p>
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
