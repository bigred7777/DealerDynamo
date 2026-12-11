import { zodResolver } from "@hookform/resolvers/zod";
import { useEffect, useRef, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";
import { Field, Select, TextInput } from "../../../ui";
import { ActionOutcome } from "../ActionOutcome";
import { ConfirmActionDialog } from "../ConfirmActionDialog";
import styles from "../Onboarding.module.css";
import { onboardingTabs } from "../stepCatalog";
import { StepPanel } from "../StepPanel";
import { useStepRun } from "../texting/useStepRun";
import { dealerEmailConnection, storeSendsEmail, usableDomain } from "./emailState";
import { blockedWords, type EmailStepProps } from "./stepProps";

const testEmailSchema = z.object({
  to: z
    .string()
    .trim()
    .min(1, { error: "Enter an email address." })
    .max(254, { error: "Enter an email address of at most 254 characters." })
    .regex(/^[^@\s]+@[^@\s]+\.[^@\s]+$/, { error: "Enter an email address such as someone@example.com." }),
});
type TestEmailFields = z.input<typeof testEmailSchema>;
type TestEmailValues = TestEmailFields & { rooftopId: string };

/** The fixed test email (`SendGridProvisioning.TestSendSubject`, `TestSendBody`). */
const testSubject = (store: string) => `Test email from ${store}`;
const testBody = (store: string) => `This is a test email from ${store} to confirm email is set up. No reply is needed.`;

/**
 * "Test email" (`sendEmailTest`, `{rooftopId, to}`): a real email from the chosen store to the address typed here, which must belong
 * to a customer already in this dealer's CRM (not opted out of email, not flagged undeliverable). The step is the group's; the store
 * only decides the From address. With more than one store nothing is chosen for the person. In bring-your-own mode only stores with a
 * domain in use can be chosen (the others are listed with why), and nothing is offered while the dealer's connection is not switched
 * on or SendGrid refuses its key (the email would fail). Every send is confirmed; the first checks that no test is already on its way.
 * A Suspended dealer sends nothing, so the action is not offered and that is said. The address is held by the form
 * only (never in the address bar, the query cache or a log; the action keeps no variables once done) and emptied after a send that
 * went out. Another test email takes a Done step back to waiting unless the chosen store already sends email; the confirmation says so.
 */
export function TestEmailStep({ tenantId, step, ready, onRefresh, readOnly, suspended, blockedBy, unavailable, mode, stores }: EmailStepProps) {
  const eligible = mode === "dealerOwned" ? stores.filter((s) => usableDomain(ready.tracks, s.id) !== undefined) : stores;
  const left = stores.filter((s) => !eligible.includes(s));
  const {
    register,
    handleSubmit,
    resetField,
    formState: { errors },
  } = useForm<TestEmailFields>({ resolver: zodResolver(testEmailSchema), defaultValues: { to: "" } });
  // The store follows the stores that can be chosen: the only one is chosen (visibly); with more than one only the person's own choice
  // counts, and a choice no longer offered is dropped, so nothing is ever chosen silently.
  const [picked, setPicked] = useState("");
  const [storeMissing, setStoreMissing] = useState(false);
  const storeRef = useRef<HTMLSelectElement>(null);
  const storeId = eligible.length === 1 ? (eligible[0]?.id ?? "") : eligible.some((s) => s.id === picked) ? picked : "";
  const run = useStepRun({
    tenantId,
    step,
    send: (api, values: TestEmailValues) =>
      api.POST("/ops/tenants/{tenantId}/onboarding/email/test-send", { params: { path: { tenantId } }, body: { rooftopId: values.rooftopId, to: values.to.trim() } }),
  });
  const state = step.status.state;
  // While waiting, the action is not offered (StepPanel): the last test is still being delivered.
  const again = state === "done";
  const waiting = state === "waiting";
  const refusal = run.action.outcome?.outcome.kind === "refused" ? run.action.outcome.outcome : undefined;
  const toRefused = refusal?.fieldErrors?.["to"] !== undefined;
  // A send that went out: the address is not kept (an "already under way" outcome sent nothing: it is kept).
  const sent = run.action.outcome?.outcome.kind === "done" && !run.action.outcome.outcome.already ? run.action.outcome.serial : undefined;
  useEffect(() => {
    if (sent !== undefined) resetField("to", { defaultValue: "" });
  }, [sent, resetField]);
  const connection = mode === "dealerOwned" ? dealerEmailConnection(ready.connections) : undefined;
  const connectionProblem =
    connection === undefined
      ? undefined
      : connection.status === "AuthFailed"
        ? "SendGrid no longer accepts the dealer's key, so a test email would not be sent. Enter a working key on the Keys step first."
        : connection.status === "Draft"
          ? "The dealer's SendGrid connection is not switched on yet, so a test email would not be sent. Switch it on in the Keys step first."
          : undefined;
  const noStore = eligible.length === 0 ? "Verify the dealer's domain or a store's own domain first: in this mode email is sent only from the dealer's own domains." : undefined;
  const storeName = (id: string) => stores.find((s) => s.id === id)?.name ?? "the store";
  const pendingStore = run.pending === undefined ? "" : storeName(run.pending.values.rooftopId);

  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={() => {
        setStoreMissing(storeId === "");
        void handleSubmit((values) => {
          if (storeId !== "") run.ask({ ...values, rooftopId: storeId }, again);
          else storeRef.current?.focus();
        })();
      }}
      runLabel={again ? "Send another test email" : "Send a test email"}
      runBusy={run.action.busy}
      runUnavailable={
        suspended ? (
          <p className={styles.line}>The dealer is Suspended, so a test email would not be sent. It can be sent once the dealer is reactivated.</p>
        ) : (
          (connectionProblem ?? (again ? noStore : (unavailable ?? blockedWords(blockedBy) ?? noStore)))
        )
      }
      outcome={
        <ActionOutcome
          outcome={run.action.outcome}
          owner={{ track: step.definition.track, rooftopId: step.rooftopId, view: step.view }}
          onShown={run.action.shown}
          tracks={onboardingTabs.email}
          hasFieldErrors={toRefused}
          doneText="The test email was queued to be sent. The result shows on this step once SendGrid reports it."
        />
      }
    >
      {!readOnly && !suspended && waiting && (
        <p className={styles.line}>The last test email is still being delivered. Its result shows here, and another can be sent once it is reported.</p>
      )}
      {!readOnly && !suspended && !waiting && (
        <form
          noValidate
          autoComplete="off"
          className={styles.inputs}
          aria-label="Test email"
          onSubmit={(event) => {
            event.preventDefault();
          }}
        >
          <p className={styles.line}>
            The test goes to a real address. It must be the email address of a customer already in this dealer's CRM, for example a staff member
            added as a customer, who has not opted out of email.
          </p>
          <Field
            label="Send from"
            required
            help="The store whose From address the test email uses."
            error={storeMissing && storeId === "" ? "Choose the store the test email is sent from." : undefined}
          >
            <Select
              ref={storeRef}
              value={storeId}
              onChange={(event) => {
                setPicked(event.target.value);
              }}
            >
              {eligible.length !== 1 && <option value="">Choose a store</option>}
              {eligible.map((s) => (
                <option key={s.id} value={s.id}>
                  {s.name}
                </option>
              ))}
            </Select>
          </Field>
          {left.length > 0 && (
            <p className={styles.muted}>Not offered, because they have no domain in use: {left.map((s) => s.name).join(", ")}.</p>
          )}
          <Field label="Email address to send to" required error={errors.to?.message ?? (toRefused ? "Enter an email address such as someone@example.com." : undefined)}>
            <TextInput type="email" autoComplete="off" spellCheck={false} {...register("to")} />
          </Field>
        </form>
      )}
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={`Send a test email to ${run.pending.values.to.trim()}?`}
          confirmLabel="Send the test email"
          tone="danger"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>A real email goes now to a real customer's address, from {pendingStore}:</p>
          <blockquote className={styles.quote}>
            Subject: {testSubject(pendingStore)}
            <br />
            {testBody(pendingStore)}
          </blockquote>
          <p className={styles.line}>Each send is a new email.</p>
          {run.pending.rerun &&
            (storeSendsEmail(ready.tracks, run.pending.values.rooftopId, mode) ? (
              <p className={styles.line}>{pendingStore} already sends email and stays that way; the result shows on this step.</p>
            ) : (
              <p className={styles.line}>This step goes back to waiting until the new email is delivered, and email cannot be put live until then.</p>
            ))}
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
