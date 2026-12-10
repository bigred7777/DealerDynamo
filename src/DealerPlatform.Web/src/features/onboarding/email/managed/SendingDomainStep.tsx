import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { useStepRun } from "../../texting/useStepRun";
import { blockedWords, type EmailStepProps } from "../stepProps";

/**
 * Managed "Sending domain" (`provisionEmailSubdomain`): the dealer's sending address on DealerDynamo's domain, its DNS records, and the
 * signed webhook SendGrid reports to. Waiting while DNS spreads: only "Refresh now" (a re-read); running it again would provision again.
 * Once done, "Run again" is always offered, confirmed with both of its effects: a new webhook address is set and the records written
 * again (the repair for `webhook-update-failed`), and stores added since get their From address. A re-run is deliberate (no "already
 * under way" check) and stays Done whatever happens.
 */
export function SendingDomainStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, blockedBy }: EmailStepProps) {
  const run = useStepRun({
    tenantId,
    step,
    send: (api) => api.POST("/ops/tenants/{tenantId}/onboarding/email/subdomain", { params: { path: { tenantId } } }),
  });
  const rerun = step.status.state === "done";
  const firstRun = !rerun && step.status.state !== "waiting";
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        rerun || firstRun
          ? () => {
              run.ask(null, rerun);
            }
          : undefined
      }
      runLabel={rerun ? "Run again" : "Set up the sending domain"}
      runBusy={run.action.busy}
      runUnavailable={firstRun ? blockedWords(blockedBy) : undefined}
      outcome={
        <ActionOutcome
          owner={{ track: step.definition.track, rooftopId: step.rooftopId, view: step.view }}
          outcome={run.action.outcome}
          onShown={run.action.shown}
          tracks={onboardingTabs.email}
          doneText={rerun ? "The sending domain was set up again." : "The sending domain was set up."}
        />
      }
    >
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={run.pending.rerun ? "Run the sending domain step again?" : `Set up the sending domain of ${dealerName}?`}
          confirmLabel={run.pending.rerun ? "Run again" : "Set up the domain"}
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          {run.pending.rerun ? (
            <>
              <p className={styles.line}>
                SendGrid gets a new webhook address for this dealer's delivery results, bounces and unsubscribes, and the domain's DNS records are
                written again. If SendGrid does not take the new address, the old one stays in use for 7 days and this step says so.
              </p>
              <p className={styles.line}>Stores added since the domain was set up get their From address now.</p>
              <p className={styles.line}>Email keeps working while this runs, and the step stays done.</p>
            </>
          ) : (
            <p className={styles.line}>
              DealerDynamo sets up {dealerName}'s sending address on its own domain, writes the DNS records for it, and sets the address where SendGrid
              reports deliveries, bounces and unsubscribes. Each store gets its From address.
            </p>
          )}
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
