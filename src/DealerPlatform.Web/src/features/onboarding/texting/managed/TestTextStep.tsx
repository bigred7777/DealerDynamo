import { zodResolver } from "@hookform/resolvers/zod";
import { useEffect } from "react";
import { useForm } from "react-hook-form";
import { Field, TextInput } from "../../../../ui";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { serverStep, unitOf } from "../../onboardingModel";
import { dealerConnectionOf } from "../../onboardingStatus";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { formatPhone, testTextBody, testTextSchema, type TestTextValues } from "../forms";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { useStepRun } from "../useStepRun";
import { useWizard } from "../../wizardContext";

/**
 * "Test text" (`sendSmsTest`, `{rooftopId, to}`): a real text from the store's number to the phone typed here, which must be a
 * customer of this dealer who agreed to texts; it is not sent during the store's quiet hours. Every press sends another text, so every
 * send is confirmed; the first checks that no test is already on its way, "Send another test text" does not. A Suspended dealer sends
 * nothing, so the action is not offered and that is said (a test text would not be sent); nor is it offered, with the reason, while a bring-your-own
 * dealer's Twilio connection is switched off (Draft) or refused by Twilio (AuthFailed). The number typed is held by the form only (never in the
 * address, the query cache or a log; the action keeps no variables once done) and the field is emptied after a send that went out.
 *
 * Another test text on a store that is not live yet takes the Done step back to waiting until the new text is delivered (and to
 * needing attention if it fails), so the store cannot be put live until then: the confirmation says so. On a live store the step stays
 * Done.
 */
export function TestTextStep({ tenantId, step, ready, onRefresh, readOnly, suspended, unitName, blockedBy, unavailable }: TextingStepProps) {
  const rooftopId = step.rooftopId;
  const {
    register,
    handleSubmit,
    reset,
    formState: { errors },
  } = useForm<TestTextValues>({ resolver: zodResolver(testTextSchema), defaultValues: { to: "" } });
  const run = useStepRun({
    tenantId,
    step,
    send: (api, values: TestTextValues) =>
      api.POST("/ops/tenants/{tenantId}/onboarding/sms/test-send", { params: { path: { tenantId } }, body: { rooftopId, to: values.to.trim() } }),
  });
  const state = step.status.state;
  // While waiting, the action is not offered (StepPanel): the last test is still being delivered.
  const again = state === "done";
  const waiting = state === "waiting";
  const refusal = run.action.outcome?.outcome.kind === "refused" ? run.action.outcome.outcome : undefined;
  const toRefused = refusal?.fieldErrors?.["to"] !== undefined;
  const live = serverStep(unitOf(ready.tracks, "SmsRooftop", rooftopId), "live")?.status === "Done";
  // Bring-your-own: the dealer's own connection sends nothing while it is switched off or Twilio refuses its keys (as for test emails).
  const connection = useWizard()?.mode === "dealerOwned" ? dealerConnectionOf(ready.connections, null) : undefined;
  const connectionProblem =
    connection?.status === "AuthFailed"
      ? "Twilio no longer accepts the dealer's keys, so a test text would not be sent. Enter working keys in the Keys step first."
      : connection?.status === "Draft"
        ? "The dealer's Twilio connection is not switched on, so a test text would not be sent. Switch it on in the Keys step first."
        : undefined;
  // A send that went out: the number is not kept in the field (an "already under way" outcome sent nothing: it is kept).
  const sent = run.action.outcome?.outcome.kind === "done" && !run.action.outcome.outcome.already ? run.action.outcome.serial : undefined;
  useEffect(() => {
    if (sent !== undefined) reset({ to: "" });
  }, [sent, reset]);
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
            <p className={styles.line}>The dealer is Suspended, so a test text would not be sent. It can be sent once the dealer is reactivated.</p>
          </>
        ) : (
          (connectionProblem ?? (again ? undefined : (unavailable ?? blockedWords(blockedBy))))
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
      {!readOnly && !suspended && waiting && (
        <p className={styles.line}>The last test text is still being delivered. Its result shows here, and another can be sent once it is reported.</p>
      )}
      {!readOnly && !suspended && !waiting && (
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
          {run.pending.rerun &&
            (live ? (
              <p className={styles.line}>{unitName} stays live; the result shows on this step.</p>
            ) : (
              <p className={styles.line}>
                This step goes back to waiting until the new text is delivered, and {unitName} cannot be put live until then.
              </p>
            ))}
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
