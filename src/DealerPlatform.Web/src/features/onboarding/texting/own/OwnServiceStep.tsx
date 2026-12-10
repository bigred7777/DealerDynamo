import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { ApiError, reasonCodeOf } from "../../../../api/problem";
import { Banner, Button, Spinner, Table, type Column } from "../../../../ui";
import shared from "../../../../ui/shared.module.css";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { stepKey } from "../../onboardingModel";
import { describeStepError } from "../../onboardingReasons";
import { configValue, dealerConnectionOf } from "../../onboardingStatus";
import { ReasonLines } from "../../ReasonLines";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import type { TrackView } from "../../types";
import { connectionsKey } from "../../useOnboarding";
import { useProvisioningAction } from "../../useProvisioningAction";
import { useWizard } from "../../wizardContext";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { campaignWords, foreignHosts, hostWords, ourHost, serviceIssues, serviceName, useAdoptionList, type AdoptionService } from "./adoption";

/** What the confirmation is about: the service, and which replacement (if any) it asks consent for. */
interface Pending {
  service: AdoptionService;
  /** The other systems' hosts the service's webhooks point to now (they are replaced). */
  foreign: string[];
  /** DealerDynamo's own host, when the server said the addresses there belong to another DealerDynamo connection. */
  ours?: string | undefined;
  rerun: boolean;
}

/**
 * Bring-your-own "Choose messaging service" (`adoptSmsService`, `{rooftopId, messagingServiceSid, replaceWebhooks}`). The dealer's
 * services are loaded only on request ("Load the dealer's messaging services"): name, campaign status in words, number count, where
 * the two webhooks point by host and whether that is DealerDynamo, and what the server would refuse as far as the list shows (the list
 * can be out of date, so "Connect" stays available and the server decides).
 *
 * Connecting is always confirmed. Webhooks pointing to another system: the confirmation names the host(s) that are replaced and sends
 * `replaceWebhooks: true`. Otherwise it sends `false`; if the server answers `webhooks-would-be-replaced` (the addresses on DealerDynamo's
 * host belong to another DealerDynamo connection), a second confirmation says so and sends `true`. The server's text is never parsed.
 * A first run reads the onboarding again and sends nothing when the service is already connected. Refusals show their remedies and
 * change nothing. After `webhooks-changed`, the connected service is connected again from its row.
 */
export function OwnServiceStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, blockedBy }: TextingStepProps) {
  const queryClient = useQueryClient();
  const wizard = useWizard();
  const rooftopId = step.rooftopId;
  const connection = dealerConnectionOf(ready.connections, rooftopId);
  const recorded = configValue(connection, "messagingServiceSid");
  const { query, load } = useAdoptionList(tenantId, rooftopId);
  const action = useProvisioningAction({
    tenantId,
    owner: { key: stepKey(step.definition.track, rooftopId, step.definition.id), title: step.definition.title, track: step.definition.track, rooftopId, serverStep: "messaging-service" },
    send: (api, values: { sid: string; replace: boolean }) =>
      api.POST("/ops/tenants/{tenantId}/onboarding/sms/adopt-service", {
        params: { path: { tenantId } },
        body: { rooftopId, messagingServiceSid: values.sid, replaceWebhooks: values.replace },
      }),
    alsoRefresh: [connectionsKey(tenantId)],
  });
  const [pending, setPending] = useState<Pending | undefined>(undefined);
  const state = step.status.state;
  const done = state === "done";
  const missing = step.status.code === "adopted-service-missing";
  // Managed-era progress: connecting is refused (engineering switches modes), so it is not offered.
  const modeSwitch = step.status.code === "mode-switch-not-supported";
  const canConnect = !readOnly && !done && blockedBy === undefined && !missing && !modeSwitch;

  const confirm = async () => {
    if (pending === undefined) return;
    const replace = pending.foreign.length > 0 || pending.ours !== undefined;
    const underWay = pending.rerun
      ? undefined
      : (tracks: readonly TrackView[]) => {
          const latest = tracks.find((t) => t.track === "SmsBrand")?.units.find((u) => u.rooftopId === rooftopId)?.steps.find((s) => s.step === "messaging-service");
          return latest?.status === "Done" || latest?.status === "WaitingOnProvider";
        };
    const result = await action.run({ sid: pending.service.sid, replace }, { alreadyUnderWay: underWay });
    if (result?.kind === "refused" && result.code === "webhooks-would-be-replaced" && !replace) {
      // The server knows these addresses belong to another DealerDynamo connection: ask again, for that, naming the host from the row.
      action.clear();
      setPending({ service: pending.service, foreign: foreignHosts(pending.service), ours: ourHost(pending.service) ?? "DealerDynamo's own address", rerun: true });
      return;
    }
    setPending(undefined);
  };

  const error = query.error;
  const keysRefused = error instanceof ApiError && reasonCodeOf(error) === "twilio-auth-failed";
  const listCode = error instanceof ApiError ? reasonCodeOf(error) : undefined;
  // Twilio refused the stored keys while listing: the server marked the connection, so the Keys step reads it again.
  useEffect(() => {
    if (keysRefused) void queryClient.invalidateQueries({ queryKey: connectionsKey(tenantId) });
  }, [keysRefused, queryClient, tenantId]);

  const columns: Column<AdoptionService>[] = [
    {
      key: "name",
      header: "Messaging service",
      rowHeader: true,
      cell: (s) => (
        <>
          <span>{serviceName(s)}</span>
          {s.sid === recorded && <span className={styles.muted}> (connected)</span>}
          <span className={styles.muted}> Twilio id ending {s.sid.slice(-4)}</span>
        </>
      ),
    },
    {
      key: "campaign",
      header: "Campaign",
      cell: (s) => (
        <>
          <span>{campaignWords(s.campaignStatus)}</span>
          {serviceIssues(s).map((issue) => (
            <span key={issue} className={styles.muted}>
              {" "}
              {issue}
            </span>
          ))}
        </>
      ),
    },
    {
      key: "numbers",
      header: "Numbers",
      align: "end",
      cell: (s) => (s.numbersTruncated ? `${String(s.numbers.length)} or more` : String(s.numbers.length)),
    },
    {
      key: "webhooks",
      header: "Webhooks point to",
      cell: (s) => (
        <>
          <span>Incoming texts: {hostWords(s.inboundRequestHost, s.inboundIsOurs)}.</span>{" "}
          <span>Delivery results: {hostWords(s.statusCallbackHost, s.statusIsOurs)}.</span>
        </>
      ),
    },
    {
      key: "action",
      header: "Action",
      hideHeader: true,
      cell: (s) =>
        canConnect ? (
          <Button
            variant="secondary"
            busy={action.busy}
            onClick={() => {
              setPending({ service: s, foreign: foreignHosts(s), rerun: false });
            }}
          >
            {s.sid === recorded ? "Connect again" : "Connect"}{" "}
            <span className={shared.visuallyHidden}>{serviceName(s)}</span>
          </Button>
        ) : null,
    },
  ];

  const list = query.data;
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      runUnavailable={done ? undefined : blockedWords(blockedBy)}
      outcome={
        <ActionOutcome
          owner={{ track: step.definition.track, rooftopId, view: step.view }}
          outcome={action.outcome}
          onShown={action.shown}
          tracks={onboardingTabs.texting}
          doneText="The messaging service is connected. Choose a number for each store next."
        />
      }
    >
      {state === "needsAttention" && step.status.code === "webhooks-changed" && (
        <p className={styles.line}>Load the list and connect the same service again (the row marked connected).</p>
      )}
      {missing && (
        <p className={styles.line}>
          The connected service no longer exists in the dealer's Twilio account. It cannot be swapped for another here: find out what happened with
          the dealer, and report it to engineering.
        </p>
      )}
      {done && <p className={styles.line}>The dealer's messaging service is connected{recorded === undefined ? "." : ` (Twilio id ending ${recorded.slice(-4)}).`}</p>}
      <p className={styles.muted}>Loading the list asks Twilio about every service and its numbers, so it can take a while. It is read only when you ask.</p>
      <div className={styles.actions}>
        <Button variant="secondary" busy={query.isFetching} onClick={load}>
          {list === undefined ? "Load the dealer's messaging services" : "Load the list again"}
        </Button>
      </div>
      {query.isFetching && <Spinner label="Reading the dealer's messaging services from Twilio" />}
      {error !== null && !query.isFetching && (
        <div className={styles.bannerWrap}>
          {keysRefused ? (
            <Banner
              tone="bad"
              title="Twilio no longer accepts the dealer's keys, so the list could not be read."
              action={
                wizard?.canSelectStep("SmsBrand", rooftopId, "own-keys") === true
                  ? {
                      label: "Go to Keys",
                      onClick: () => {
                        wizard.select("own-keys");
                      },
                    }
                  : undefined
              }
            >
              <p className={styles.line}>Texting through this account stops until working keys are entered in the Keys step.</p>
            </Banner>
          ) : listCode !== undefined ? (
            <Banner tone="bad" title={describeStepError(listCode).title}>
              <ReasonLines code={listCode} />
            </Banner>
          ) : (
            <Banner tone="bad" title="The dealer's messaging services could not be read.">
              <p className={styles.line}>Nothing was changed. Try loading the list again.</p>
            </Banner>
          )}
        </div>
      )}
      {list !== undefined && (
        <>
          {list.truncated && (
            <p className={styles.line}>
              The list was cut short: the dealer's account has more services, or a service has more numbers, than DealerDynamo reads. If the service
              you need is missing, ask the dealer to remove services they no longer use.
            </p>
          )}
          <Table columns={columns} rows={list.services} rowKey={(s) => s.sid} caption="The dealer's messaging services" empty="The dealer's Twilio account has no messaging services." />
        </>
      )}
      {pending !== undefined && (
        <ConfirmActionDialog
          title={`Connect "${serviceName(pending.service)}" for ${dealerName}?`}
          confirmLabel={pending.foreign.length > 0 || pending.ours !== undefined ? "Replace the webhooks and connect" : "Connect the service"}
          tone={pending.foreign.length > 0 || pending.ours !== undefined ? "danger" : "primary"}
          busy={action.busy}
          onClose={() => {
            setPending(undefined);
          }}
          onConfirm={() => void confirm()}
        >
          <p className={styles.line}>
            DealerDynamo checks the service, then changes only its two webhook addresses (incoming texts and delivery results) so they come to
            DealerDynamo. Nothing else in the dealer's Twilio account is changed. The texting registration steps are then marked done.
          </p>
          {pending.foreign.length > 0 && (
            <p className={styles.line}>
              Its webhooks now go to {pending.foreign.join(" and ")}. Connecting replaces them: that system stops receiving this service's incoming
              texts and delivery results. Do this only once the dealer has agreed.
            </p>
          )}
          {pending.ours !== undefined && (
            <p className={styles.line}>
              Its webhooks go to DealerDynamo's own address ({pending.ours}), but they may belong to another DealerDynamo connection, for example
              another dealer with keys to this Twilio account. Connecting moves them here: that connection stops receiving this service's replies and
              STOP messages. Find out which connection uses it before you confirm.
            </p>
          )}
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
