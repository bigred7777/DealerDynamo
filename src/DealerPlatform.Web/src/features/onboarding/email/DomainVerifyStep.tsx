import { useRef, useState } from "react";
import { currentSessionGeneration } from "../../../api/queryClient";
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
import type { ProvisioningView } from "../types";
import { DomainRecords } from "./DomainRecords";
import { boundedRead } from "../useProvisioningAction";
import { checkOfRequestedDomain, checkRan, dmarcStateOf, domainRequestOf, requestedDomain, verifyStepKey } from "./emailState";
import { useOwnDomainRecords } from "./ownDomain";
import { blockedWords, type EmailStepProps } from "./stepProps";
import { verifyConsequence } from "./wording";

/**
 * "Verify the dealer's domain" / "Verify the store's domain" (`verifyEmailOwnDomain`, `{rooftopId?}`): SendGrid checks the DNS records,
 * then DealerDynamo the DMARC record; when both are found the domain is verified and in use at once (the unit's `live` step too). Not a
 * waiting step: a refusal leaves the server's state (records not found, DMARC missing or not answered) with its reason, and nothing
 * checks again by itself. The first check of the domain requested now is confirmed, because of what a success does at once
 * (`verifyConsequence`); whether it was checked is read from the server's rows (`checkOfRequestedDomain`), so it holds after a reload
 * and after another domain was requested, and from this session's own checks of this very request (the action store's
 * `checkedRequest`), because the server does not stamp a check that ends exactly as the one before. After that "Check now" runs the same
 * check without a confirmation (it never takes a verified domain down).
 * The verify request names no domain, so every check (confirmed or "Check now") first reads the onboarding again and sends nothing when
 * the domain request is no longer the one the button or the dialog was built from (`domainRequestOf`): the step then shows the domain
 * requested now, whose first check is confirmed. A failed read sends nothing. One check at a time: the run and the records' read after
 * it share one busy state. The outcome is kept with the request it was about, so it shows on the step while that request stands.
 */
export function DomainVerifyStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, unitName, blockedBy, mode }: EmailStepProps) {
  const rooftopId = step.rooftopId;
  const isGroup = rooftopId === null;
  const domain = requestedDomain(ready.tracks, rooftopId);
  const request = domainRequestOf(ready.tracks, rooftopId);
  const records = useOwnDomainRecords(tenantId, rooftopId);
  const store = useActionStore();
  const key = verifyStepKey(rooftopId);
  // The request a check now running is of, for its answer.
  const checking = useRef<string | undefined>(undefined);
  // The variables are the request the confirmation was opened for (the request itself sends none).
  const run = useStepRun<string | undefined, ProvisioningView>({
    tenantId,
    step,
    send: (api) => api.POST("/ops/tenants/{tenantId}/onboarding/email/own-domain/verify", { params: { path: { tenantId } }, body: { rooftopId } }),
    onAnswer: (outcome) => {
      const checked = checking.current;
      if (checked === undefined || !checkRan(outcome) || outcome.kind === "done") return;
      // The step now reads as the check left it (Needs attention); its own outcome says so, so the rail does not announce it too.
      store.expectChange(key, stateWords.needsAttention);
      store.noteCheckedRequest(key, checked);
    },
  });
  const once = useSingleFlight();
  const [rereading, setRereading] = useState(false);
  const lastCheck = checkOfRequestedDomain(ready.tracks, rooftopId, store.checkedRequest(key, request));
  const checkedBefore = lastCheck !== undefined;
  const done = step.status.state === "done";
  const group = unitOf(ready.tracks, "EmailGroup", null);
  const notDone = (["test-send", "live"] as const).filter((name) => serverStep(group, name)?.status !== "Done");
  const outcome = run.action.outcome;
  // A result is shown while the request it was about is still the one requested; "the domain changed" is about the change itself.
  const shownOutcome =
    outcome !== undefined && ((outcome.about !== undefined && outcome.about === request) || (outcome.outcome.kind === "refused" && outcome.outcome.code === "own-domain-changed"))
      ? outcome
      : undefined;
  /**
   * One check of `pressedFor` (the request the button or the dialog was built from, undefined when it could not be told): the onboarding
   * read again, the check sent only while that request still stands, then one read of the records, all inside one busy state.
   */
  const check = (pressedFor: string | undefined, confirmed: boolean) =>
    void once(async () => {
      const session = currentSessionGeneration();
      setRereading(true);
      checking.current = pressedFor;
      try {
        await run.action.run(pressedFor, {
          session,
          about: pressedFor,
          stillShown: (tracks) => pressedFor !== undefined && domainRequestOf(tracks, rooftopId) === pressedFor,
          // A first check: someone else may have verified the domain meanwhile.
          alreadyUnderWay: confirmed
            ? (tracks) => serverStep(unitOf(tracks, step.definition.track, rooftopId), "domain-verified")?.status === "Done"
            : undefined,
        });
        if (confirmed) run.cancel();
        if (!readOnly) await boundedRead(records.reload());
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
                check(request, false);
              }
            : () => {
                run.ask(request);
              }
      }
      runLabel={checkedBefore ? "Check now" : "Verify the domain"}
      runBusy={run.action.busy || rereading}
      runUnavailable={domain === undefined ? blockedWords(blockedBy) : undefined}
      outcome={
        <ActionOutcome
          owner={{ track: step.definition.track, rooftopId, view: step.view }}
          outcome={shownOutcome}
          onShown={run.action.shown}
          tracks={[step.definition.track, ...onboardingTabs.email]}
          doneText={`The domain is verified and in use for ${isGroup ? `${unitName}'s stores` : unitName}.`}
        />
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
          title={`Verify ${domainOf(run.pending.values) ?? domain} for ${isGroup ? dealerName : unitName}?`}
          confirmLabel="Verify the domain"
          busy={run.action.busy || rereading}
          onClose={run.cancel}
          onConfirm={() => {
            if (run.pending !== undefined) check(run.pending.values, true);
          }}
        >
          <p className={styles.line}>SendGrid checks that the dealer has published the DNS records, then DealerDynamo checks the DMARC record.</p>
          {verifyConsequence({ mode, unit: isGroup ? dealerName : unitName, domain: domainOf(run.pending.values) ?? domain, isGroup, notDone }).map((line) => (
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

/** The domain of a request (`domainRequestOf`). */
function domainOf(request: string | undefined): string | undefined {
  if (request === undefined) return undefined;
  const bar = request.lastIndexOf("|");
  return bar === -1 ? request : request.slice(0, bar);
}
