import { useRef, useState } from "react";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { ActionOutcome } from "../ActionOutcome";
import { useActionStore } from "../actionStore";
import { ConfirmActionDialog } from "../ConfirmActionDialog";
import styles from "../Onboarding.module.css";
import { serverStep, unitOf } from "../onboardingModel";
import { stateWords } from "../onboardingStatus";
import { onboardingTabs } from "../stepCatalog";
import { StepPanel } from "../StepPanel";
import { useStepRun } from "../texting/useStepRun";
import { DomainRecords } from "./DomainRecords";
import { checkOfRequestedDomain, checkRan, dmarcStateOf, requestedDomain, verifyStepKey } from "./emailState";
import { useOwnDomainRecords } from "./ownDomain";
import { blockedWords, type EmailStepProps } from "./stepProps";
import { verifyConsequence } from "./wording";

/**
 * "Verify the dealer's domain" / "Verify the store's domain" (`verifyEmailOwnDomain`, `{rooftopId?}`): SendGrid checks the DNS records,
 * then DealerDynamo the DMARC record; when both are found the domain is verified and in use at once (the unit's `live` step too). Not a
 * waiting step: a refusal leaves the server's state (records not found, DMARC missing or not answered) with its reason, and nothing
 * checks again by itself. The first check of the domain requested now is confirmed, because of what a success does at once
 * (`verifyConsequence`); whether it was checked is read from the server's rows (`checkOfRequestedDomain`), so it holds after a reload
 * and after another domain was requested, and from this session's own checks (the action store's `checkedDomain`), because the server
 * does not stamp a check that ends exactly as the one before. After that "Check now" runs the same check without a confirmation (it never takes a
 * verified domain down). One check at a time: the run and the records' read after it share one busy state.
 */
export function DomainVerifyStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, unitName, blockedBy, mode }: EmailStepProps) {
  const rooftopId = step.rooftopId;
  const isGroup = rooftopId === null;
  const domain = requestedDomain(ready.tracks, rooftopId);
  const records = useOwnDomainRecords(tenantId, rooftopId);
  const store = useActionStore();
  const key = verifyStepKey(rooftopId);
  // The domain a check now running is of, for its answer.
  const checking = useRef<string | undefined>(undefined);
  const run = useStepRun({
    tenantId,
    step,
    send: (api) => api.POST("/ops/tenants/{tenantId}/onboarding/email/own-domain/verify", { params: { path: { tenantId } }, body: { rooftopId } }),
    onAnswer: (outcome) => {
      const checked = checking.current;
      if (checked === undefined || !checkRan(outcome) || outcome.kind === "done") return;
      // The step now reads as the check left it (Needs attention); its own outcome says so, so the rail does not announce it too.
      store.expectChange(key, stateWords.needsAttention);
      store.noteCheckedDomain(key, checked);
    },
  });
  const once = useSingleFlight();
  const [rereading, setRereading] = useState(false);
  // The domain this person's last check here was of: a result is shown only while that domain is still the one requested.
  const [checkedFor, setCheckedFor] = useState<string | undefined>(undefined);
  const lastCheck = checkOfRequestedDomain(ready.tracks, rooftopId, domain !== undefined && store.checkedDomain(key, domain));
  const checkedBefore = lastCheck !== undefined;
  const done = step.status.state === "done";
  const group = unitOf(ready.tracks, "EmailGroup", null);
  const notDone = (["test-send", "live"] as const).filter((name) => serverStep(group, name)?.status !== "Done");
  /** The check itself (a first one confirmed, or "Check now"), then one read of the records, all inside one busy state. */
  const check = (send: () => Promise<unknown>) =>
    void once(async () => {
      setRereading(true);
      setCheckedFor(domain);
      checking.current = domain;
      try {
        await send();
        if (!readOnly) await records.reload();
      } finally {
        checking.current = undefined;
        setRereading(false);
      }
    });
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        done
          ? undefined
          : checkedBefore
            ? () => {
                check(() => run.action.run(null));
              }
            : () => {
                run.ask(null);
              }
      }
      runLabel={checkedBefore ? "Check now" : "Verify the domain"}
      runBusy={run.action.busy || rereading}
      runUnavailable={domain === undefined ? blockedWords(blockedBy) : undefined}
      outcome={
        checkedFor !== undefined && checkedFor === domain ? (
          <ActionOutcome
            owner={{ track: step.definition.track, rooftopId, view: step.view }}
            outcome={run.action.outcome}
            onShown={run.action.shown}
            tracks={onboardingTabs.email}
            doneText={`The domain is verified and in use for ${isGroup ? `${unitName}'s stores` : unitName}.`}
          />
        ) : undefined
      }
    >
      {domain !== undefined && (
        <>
          <p className={styles.line}>Domain: {domain}</p>
          {!done && (
            <p className={styles.line}>
              {checkedBefore ? "" : "This domain has not been checked yet. "}DealerDynamo does not check again by itself. Press{" "}
              {checkedBefore ? "Check now" : "Verify the domain"} once the dealer has published every record below, including the DMARC record.
            </p>
          )}
          <DomainRecords tenantId={tenantId} records={records} domain={domain} dmarc={dmarcStateOf(lastCheck)} readOnly={readOnly} />
        </>
      )}
      {run.pending !== undefined && domain !== undefined && (
        <ConfirmActionDialog
          title={`Verify ${domain} for ${isGroup ? dealerName : unitName}?`}
          confirmLabel="Verify the domain"
          busy={run.action.busy || rereading}
          onClose={run.cancel}
          onConfirm={() => {
            check(() => run.confirm());
          }}
        >
          <p className={styles.line}>SendGrid checks that the dealer has published the DNS records, then DealerDynamo checks the DMARC record.</p>
          {verifyConsequence({ mode, unit: isGroup ? dealerName : unitName, domain, isGroup, notDone }).map((line) => (
            <p key={line} className={styles.line}>
              {line}
            </p>
          ))}
          <p className={styles.line}>If something is not found yet, nothing changes and this step says what is missing.</p>
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
