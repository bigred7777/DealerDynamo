import { useState } from "react";
import type { WebhookHost } from "../../../../api/problem";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { useStepRun } from "../../texting/useStepRun";
import type { TrackView } from "../../types";
import { connectionsKey } from "../../useOnboarding";
import { blockedWords, type EmailStepProps } from "../stepProps";

/** What the server names a webhook address that is not a URL (`SendGridAdoption.HostOf`). */
const notAUrl = "(not a URL)";

/** Whether the dealer's account is already connected in freshly read tracks (someone else got there first). */
const connectedIn = (tracks: readonly TrackView[]) => {
  const steps = tracks.find((t) => t.track === "EmailGroup")?.units.find((u) => u.rooftopId === null)?.steps ?? [];
  return ["subuser", "subdomain"].every((name) => steps.some((s) => s.step === name && s.status === "Done" && s.adopted));
};

/**
 * Bring-your-own "Connect account" (`adoptEmailAccount`, `{replaceWebhook}`): DealerDynamo's signed event webhook in the dealer's own
 * SendGrid account; the connect steps are then done. Always confirmed, and sent first with `replaceWebhook: false`. When the server
 * answers `webhooks-would-be-replaced`, a second confirmation names the hosts that very refusal read (`webhookHosts`; a DealerDynamo
 * host is hedged as possibly another DealerDynamo connection), and only then is `replaceWebhook: true` sent. Nothing lists the
 * account's webhooks beforehand and the refusal's `detail` is never parsed: a refusal without hosts offers no replacement. The server
 * replaces whatever single webhook is there by then, which the confirmation says. Managed-era progress shows the mode-switch remedy
 * and offers no Connect. "Connect again" repairs `webhooks-changed`.
 */
export function ConnectStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, blockedBy }: EmailStepProps) {
  const run = useStepRun({
    tenantId,
    step,
    send: (api, replaceWebhook: boolean) =>
      api.POST("/ops/tenants/{tenantId}/onboarding/email/adopt", { params: { path: { tenantId } }, body: { replaceWebhook } }),
    alsoRefresh: [connectionsKey(tenantId)],
  });
  // The hosts the last `webhooks-would-be-replaced` refusal named: the replacement is confirmed from these, and only these.
  const [replacing, setReplacing] = useState<readonly WebhookHost[] | undefined>(undefined);
  const status = step.status;
  const modeSwitch = status.state === "needsAttention" && status.code === "mode-switch-not-supported";
  const canRun = !modeSwitch && status.state !== "done" && status.state !== "waiting";
  const again = status.state === "needsAttention" && status.code === "webhooks-changed";
  const outcome = run.action.outcome?.outcome;
  const limitHosts = outcome?.kind === "refused" && outcome.code === "webhook-limit-reached" ? (outcome.webhookHosts ?? []) : [];

  // A background re-read can show the account connected meanwhile (someone else, or this person in another tab): the replacement is
  // then no longer needed and is not offered.
  const connectedMeanwhile = replacing !== undefined && connectedIn(ready.tracks);
  const connect = async () => {
    setReplacing(undefined);
    const result = await run.action.run(false, { alreadyUnderWay: connectedIn });
    run.cancel();
    if (result?.kind === "refused" && result.code === "webhooks-would-be-replaced" && result.webhookHosts !== undefined && result.webhookHosts.length > 0) {
      setReplacing(result.webhookHosts);
    }
  };
  const replace = async () => {
    await run.action.run(true);
    setReplacing(undefined);
  };

  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        canRun
          ? () => {
              run.ask(false, again);
            }
          : undefined
      }
      runLabel={again ? "Connect again" : "Connect the account"}
      runBusy={run.action.busy}
      runUnavailable={canRun && !again ? blockedWords(blockedBy) : undefined}
      outcome={
        <ActionOutcome
          owner={{ track: step.definition.track, rooftopId: null, view: step.view }}
          outcome={run.action.outcome}
          onShown={run.action.shown}
          tracks={onboardingTabs.email}
          doneText="The dealer's SendGrid account is connected."
        />
      }
    >
      {modeSwitch && <p className={styles.line}>Connect is not offered: switching this dealer's email between managed and bring-your-own needs engineering.</p>}
      {limitHosts.length > 0 && (
        <p className={styles.line}>
          The account's event webhooks now send to:{" "}
          {limitHosts.map((h) => (h.host === notAUrl ? "an address that is not a valid web address" : h.host)).join(", ")}.
        </p>
      )}
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={again ? `Connect ${dealerName}'s SendGrid account again?` : `Connect ${dealerName}'s SendGrid account?`}
          confirmLabel={again ? "Connect again" : "Connect the account"}
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void connect()}
        >
          <p className={styles.line}>
            DealerDynamo adds its own signed event webhook to the dealer's SendGrid account, so deliveries, bounces, unsubscribes and spam reports
            come back to the CRM. The dealer's other webhooks are not touched, and nothing else in the account is changed.
          </p>
          <p className={styles.line}>
            If the dealer's plan has no free webhook, nothing is changed: you are told what is in the way, and asked before anything is replaced.
          </p>
        </ConfirmActionDialog>
      )}
      {connectedMeanwhile && (
        <p className={styles.line} role="status">
          The account was connected meanwhile, so nothing needs to be replaced and nothing was sent.
        </p>
      )}
      {replacing !== undefined && !connectedMeanwhile && (
        <ConfirmActionDialog
          title={`Replace the webhook in ${dealerName}'s SendGrid account?`}
          confirmLabel="Replace the webhook and connect"
          tone="danger"
          busy={run.action.busy}
          onClose={() => {
            setReplacing(undefined);
          }}
          onConfirm={() => void replace()}
        >
          {replacing.map((h) =>
            h.host === notAUrl ? (
              <p key={h.host} className={styles.line}>
                The account's only event webhook now sends to an address that is not a valid web address. Connecting replaces it. Do this only
                once the dealer has agreed.
              </p>
            ) : h.ours ? (
              <p key={h.host} className={styles.line}>
                The account's webhook sends to {h.host}, DealerDynamo's own address, but it may belong to another DealerDynamo connection, for example
                another dealer with a key to this SendGrid account. Connecting moves it here: that connection stops receiving this account's
                deliveries, bounces, unsubscribes and spam reports. Find out which connection uses it before you confirm.
              </p>
            ) : (
              <p key={h.host} className={styles.line}>
                The account's only event webhook now sends to {h.host}. Connecting replaces it: that system stops receiving this account's deliveries,
                bounces, unsubscribes and spam reports. Do this only once the dealer has agreed.
              </p>
            ),
          )}
          <p className={styles.line}>If the dealer changes the webhook in the meantime, that one is replaced instead.</p>
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
