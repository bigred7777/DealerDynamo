import { useEffect, useRef, useState } from "react";
import { Button } from "../../../ui";
import styles from "../Onboarding.module.css";
import { SetStepDialog } from "../SetStepDialog";
import { StepPanel } from "../StepPanel";
import emailStyles from "./Email.module.css";
import { goLiveConditions, storeLines } from "./emailState";
import { blockedWords, type EmailStepProps } from "./stepProps";

/**
 * Email "Go live" (manual; `setOnboardingStep` `EmailGroup/live` Done with a reason): staff sign-off for the whole group.
 * - Bring-your-own: the four conditions a store needs (account connected, a verified own domain, the test email delivered, the
 *   sign-off), each with its state in words, and each store's state ("Not live: needs its own domain"). "Mark as done" is offered only
 *   once the first three hold (the server refuses `own-domain-required`, then the earlier steps, otherwise; its refusal shows if it
 *   still comes).
 * - Managed: the sign-off puts the group's stores on DealerDynamo's domain live.
 * On a live group, "Take email out of live" sets the step to ActionRequired with a reason (the server allows any status on this manual
 * step); in managed mode stores sending from a verified own domain keep sending, which the confirmation says.
 */
export function GoLiveStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, suspended, blockedBy, unavailable, mode, stores }: EmailStepProps) {
  const [takingOut, setTakingOut] = useState(false);
  const live = step.status.state === "done";
  const focusPanel = useRef(false);
  useEffect(() => {
    if (live || !focusPanel.current) return;
    focusPanel.current = false;
    document.querySelector<HTMLElement>("[data-wizard-heading]")?.focus();
  }, [live]);
  const storeName = (id: string) => stores.find((s) => s.id === id)?.name ?? "a store";
  const conditions = mode === "dealerOwned" ? goLiveConditions(ready.tracks, stores.map((s) => s.id), storeName) : [];
  const firstMissing = conditions.find((c) => c.id !== "signedOff" && !c.met);
  const missingWords =
    firstMissing === undefined
      ? undefined
      : firstMissing.id === "connected"
        ? "Connect the dealer's SendGrid account first."
        : firstMissing.id === "domain"
          ? "Verify the dealer's domain or a store's own domain first."
          : "Wait until the test email is delivered.";
  const takenOut = step.status.state === "needsAttention" && step.status.code === undefined;
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      manual={{
        tenantId,
        unavailable: unavailable ?? missingWords ?? blockedWords(blockedBy),
        confirmTitle: `Put ${dealerName} live for email?`,
        confirmLabel: "Put live",
        reasonHelp: "Why email can go live now, for example that the test email arrived. It is kept in the dealer's history with your name.",
        confirmation: (
          <>
            <p className={styles.line}>
              {mode === "dealerOwned"
                ? `From now on every store of ${dealerName} with a domain in use sends email: replies, automated follow-ups, appointment reminders and campaigns, as far as its contract and settings allow.`
                : `From now on every store of ${dealerName} sends email: replies, automated follow-ups, appointment reminders and campaigns, as far as its contract and settings allow.`}
            </p>
            {mode === "dealerOwned" && <p className={styles.line}>Stores without a domain of their own or the dealer's still send nothing.</p>}
            <p className={styles.line}>Staff can take email out of live again.</p>
            {suspended && <p className={styles.line}>The dealer is Suspended, so nothing is sent until it is reactivated.</p>}
          </>
        ),
      }}
    >
      {mode === "dealerOwned" && (
        <>
          <h4 className={styles.subheading}>What a store needs to send email</h4>
          <ol className={emailStyles.checklist}>
            {conditions.map((c) => (
              <li key={c.id}>
                {c.label}: {c.words}
              </li>
            ))}
          </ol>
          <h4 className={styles.subheading}>Stores</h4>
          <ul className={styles.facts}>
            {storeLines(ready.tracks, stores).map((s) => (
              <li key={s.id}>
                {s.name}: {s.words}
              </li>
            ))}
          </ul>
        </>
      )}
      {live && (
        <p className={styles.line}>
          Email is live for {dealerName}
          {suspended ? ", but the dealer is Suspended, so nothing is sent until it is reactivated" : ""}.
        </p>
      )}
      {takenOut && <p className={styles.line}>Email is not live: staff took it out of live. Mark this step as done to put it live again.</p>}
      {live && !readOnly && (
        <Button
          variant="danger"
          onClick={() => {
            setTakingOut(true);
          }}
        >
          Take email out of live
        </Button>
      )}
      {takingOut && step.definition.serverStep !== null && (
        <SetStepDialog
          tenantId={tenantId}
          track={step.definition.track}
          rooftopId={null}
          step={step.definition.serverStep}
          openedWith={step.view}
          target="ActionRequired"
          title={`Take ${dealerName} out of live for email?`}
          confirmLabel="Take out of live"
          tone="danger"
          reasonHelp="Why the dealer must stop sending email. It is kept in the dealer's history with your name."
          doneMessage="Email was taken out of live."
          onClose={() => {
            setTakingOut(false);
          }}
          onDone={() => {
            focusPanel.current = true;
            setTakingOut(false);
          }}
        >
          {mode === "dealerOwned" ? (
            <p className={styles.line}>Every store of {dealerName} stops sending email at once.</p>
          ) : (
            <p className={styles.line}>
              Stores of {dealerName} sending from DealerDynamo's domain stop sending email at once. Stores sending from a verified domain of their
              own or the dealer's keep sending.
            </p>
          )}
          <p className={styles.line}>Its accounts, domains and test result stay. Marking this step as done puts it live again.</p>
        </SetStepDialog>
      )}
    </StepPanel>
  );
}
