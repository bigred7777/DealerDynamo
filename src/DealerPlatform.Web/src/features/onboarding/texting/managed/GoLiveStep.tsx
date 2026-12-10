import { useEffect, useRef, useState } from "react";
import { Button } from "../../../../ui";
import styles from "../../Onboarding.module.css";
import { SetStepDialog } from "../../SetStepDialog";
import { StepPanel } from "../../StepPanel";
import { blockedWords, type TextingStepProps } from "../stepProps";

/**
 * "Go live" (manual; `setOnboardingStep` `SmsRooftop/live` Done with a reason): from then on the store sends texts. On a live store,
 * "Take this store out of live" sets the step to ActionRequired (any other status than Done stops the store's texting at once; the
 * server allows it on this manual step), with a reason; "Mark as done" puts it live again.
 */
export function GoLiveStep({ tenantId, step, ready, onRefresh, readOnly, suspended, unitName, blockedBy, unavailable }: TextingStepProps) {
  const [takingOut, setTakingOut] = useState(false);
  const live = step.status.state === "done";
  const outButton = useRef<HTMLButtonElement>(null);
  const focusPanel = useRef(false);
  useEffect(() => {
    if (live || !focusPanel.current) return;
    focusPanel.current = false;
    document.querySelector<HTMLElement>("[data-wizard-heading]")?.focus();
  }, [live]);
  const takenOut = step.status.state === "needsAttention" && step.status.code === undefined;
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      manual={{
        tenantId,
        unavailable: unavailable ?? blockedWords(blockedBy),
        confirmTitle: `Put ${unitName} live for texting?`,
        confirmLabel: "Put live",
        reasonHelp: "Why the store can go live now, for example that the test text arrived. It is kept in the dealer's history with your name.",
        confirmation: (
          <>
            <p className={styles.line}>
              From now on {unitName} sends texts: replies, automated follow-ups, appointment reminders and campaigns, as far as its contract and
              settings allow.
            </p>
            <p className={styles.line}>Staff can take it out of live again.</p>
            {suspended && <p className={styles.line}>The dealer is Suspended, so nothing is sent until it is reactivated.</p>}
          </>
        ),
      }}
    >
      {live && (
        <p className={styles.line}>
          {unitName} is live for texting{suspended ? ", but the dealer is Suspended, so nothing is sent until it is reactivated" : ""}.
        </p>
      )}
      {takenOut && <p className={styles.line}>{unitName} is not live: staff took it out of live. Mark this step as done to put it live again.</p>}
      {live && !readOnly && (
        <Button
          ref={outButton}
          variant="danger"
          onClick={() => {
            setTakingOut(true);
          }}
        >
          Take this store out of live
        </Button>
      )}
      {takingOut && step.definition.serverStep !== null && (
        <SetStepDialog
          tenantId={tenantId}
          track={step.definition.track}
          rooftopId={step.rooftopId}
          step={step.definition.serverStep}
          openedWith={step.view}
          target="ActionRequired"
          title={`Take ${unitName} out of live?`}
          confirmLabel="Take out of live"
          tone="danger"
          reasonHelp="Why the store must stop texting. It is kept in the dealer's history with your name."
          doneMessage={`${unitName} was taken out of live.`}
          onClose={() => {
            setTakingOut(false);
          }}
          onDone={() => {
            focusPanel.current = true;
            setTakingOut(false);
          }}
        >
          <p className={styles.line}>
            {unitName} stops sending texts at once. Single texts that fall due while it is out of live are not sent, not even later.
          </p>
          <p className={styles.line}>
            A campaign that is sending pauses, and carries on if the store is put live again within 24 hours; after that its remaining customers are
            skipped. To stop a campaign, cancel it in the dealer's Campaigns.
          </p>
          <p className={styles.line}>Its phone number and registration stay. Marking this step as done puts it live again.</p>
        </SetStepDialog>
      )}
    </StepPanel>
  );
}
