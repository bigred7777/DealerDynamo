import { useState } from "react";
import { currentSessionGeneration } from "../../../../api/queryClient";
import { useSingleFlight } from "../../../../app/useSingleFlight";
import { Button, Dialog, Spinner, Table, type Column } from "../../../../ui";
import shared from "../../../../ui/shared.module.css";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { stepKey } from "../../onboardingModel";
import { configValue, dealerConnectionOf } from "../../onboardingStatus";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import type { TrackView } from "../../types";
import { connectionsKey } from "../../useOnboarding";
import { boundedRead, useProvisioningAction } from "../../useProvisioningAction";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { AdoptionListError } from "./AdoptionListError";
import { campaignWords, hostWords, serviceIssues, serviceName, targetWords, useAdoptionList, webhookTargets, type AdoptionService, type WebhookTarget } from "./adoption";

/**
 * What the confirmation is about: the service, and the addresses it names. The first confirmation names the addresses of the list as
 * loaded, as information only (it is always sent without consent). Only the second one, built from a row read again after the server's
 * `webhooks-would-be-replaced`, asks consent for the addresses it names (`consent`).
 */
interface Pending {
  service: AdoptionService;
  /** Addresses on other systems' hosts (replaced, when `consent`). */
  foreign: WebhookTarget[];
  /** Addresses on DealerDynamo's own host that may belong to another DealerDynamo connection (moved here, when `consent`). */
  ours: WebhookTarget[];
  /** Sent with `replaceWebhooks: true`: only from the second confirmation, built from the freshly read row. */
  consent: boolean;
  /** The session the person's first press of Connect was made in (nothing is sent once another session has begun). */
  session?: number | undefined;
  /**
   * After the server's refusal the list was read again and nothing can be confirmed: `changed` (the fresh row names nothing to
   * replace), `gone` (the service is no longer in the dealer's account), `notListed` (not in a list that was cut short, so it may still
   * be there), `unread` (the list could not be read again; `error`).
   */
  blocked?: "changed" | "gone" | "notListed" | "unread" | undefined;
  error?: unknown;
  rerun: boolean;
}

/**
 * The addresses a row's confirmation names: another system's address, or a DealerDynamo address on a service this connection has not
 * recorded (it may be another connection's). `all` (the fresh row after the server's refusal): every address, since the server says one
 * is not this connection's. On the first confirmation they are information only; `replaceWebhooks: true` is sent only from the second
 * one (`consent`), which names every non-empty address of the row read again for it.
 */
function namedFor(service: AdoptionService, recorded: string | undefined, rerun: boolean, all = false): Pending {
  const targets = webhookTargets(service);
  const foreign = targets.filter((t) => !t.ours);
  const ours = targets.filter((t) => t.ours);
  const named = all || foreign.length > 0 || (service.sid !== recorded && ours.length > 0);
  return { service, foreign: named ? foreign : [], ours: named ? ours : [], consent: all && targets.length > 0, rerun };
}

/**
 * Bring-your-own "Choose messaging service" (`adoptSmsService`, `{rooftopId, messagingServiceSid, replaceWebhooks}`). The dealer's
 * services are loaded only on request ("Load the dealer's messaging services"): name, campaign status in words, number count, where
 * the two webhooks point by host and whether that is DealerDynamo, and what the server would refuse as far as the list shows (the list
 * can be out of date, so "Connect" stays available and the server decides).
 *
 * Connecting is always confirmed, and the first press always sends `replaceWebhooks: false` (the list may be out of date: what it
 * shows is information only). If the server answers `webhooks-would-be-replaced`, the list is read again and a second confirmation is
 * built from the fresh row only, naming every address of it (per address, what it receives; DealerDynamo's own hedged as possibly
 * another connection's); only that one sends `true` (a failed read, a service no longer listed or a row naming nothing: no consent, no
 * write). One busy state covers the run and the re-read. The server's text is never parsed. While the list cannot be read, Connect is
 * not offered and the table is said to be from the last time it could be read.
 * A first run reads the onboarding again and sends nothing when the service is already connected. Refusals show their remedies and
 * change nothing. After `webhooks-changed`, the connected service is connected again from its row.
 */
export function OwnServiceStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, blockedBy }: TextingStepProps) {
  const rooftopId = step.rooftopId;
  const connection = dealerConnectionOf(ready.connections, rooftopId);
  const recorded = configValue(connection, "messagingServiceSid");
  const { query, load, reload } = useAdoptionList(tenantId, rooftopId);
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

  // One busy state over the run and the re-read after a refusal: a press meanwhile sends nothing.
  const [working, setWorking] = useState(false);
  const runOnce = useSingleFlight();
  const confirm = () =>
    runOnce(async () => {
      if (pending === undefined || pending.blocked !== undefined) return;
      const session = pending.session ?? currentSessionGeneration();
      setWorking(true);
      try {
        const replace = pending.consent;
        const underWay = pending.rerun
          ? undefined
          : (tracks: readonly TrackView[]) => {
              const latest = tracks.find((t) => t.track === "SmsBrand")?.units.find((u) => u.rooftopId === rooftopId)?.steps.find((s) => s.step === "messaging-service");
              return latest?.status === "Done" || latest?.status === "WaitingOnProvider";
            };
        const result = await action.run({ sid: pending.service.sid, replace }, { alreadyUnderWay: underWay, session });
        if (result?.kind === "refused" && result.code === "webhooks-would-be-replaced" && !replace) {
          // The list may be out of date: read it again and ask only from a row this read returned (every address on DealerDynamo's host
          // counts then, since the server says one is not this connection's). Nothing freshly read, or nothing to name: no consent.
          action.clear();
          const fresh = await boundedRead(reload());
          const nothing = { service: pending.service, foreign: [], ours: [], consent: false, rerun: true };
          if (fresh === "timeout" || !fresh.ok) {
            setPending({ ...nothing, blocked: "unread", error: fresh === "timeout" ? undefined : fresh.error });
            return;
          }
          const row = fresh.list.services.find((x) => x.sid === pending.service.sid);
          if (row === undefined) {
            setPending({ ...nothing, blocked: fresh.list.truncated ? "notListed" : "gone" });
            return;
          }
          const next = { ...namedFor(row, recorded, true, true), session };
          setPending(next.consent ? next : { ...next, blocked: "changed" });
          return;
        }
        setPending(undefined);
      } finally {
        setWorking(false);
      }
    });

  const error = query.error;
  // The last read of the list failed (TanStack keeps the list before it): Connect is not offered from that list.
  const listUnread = query.isError;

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
        canConnect && !listUnread ? (
          <Button
            variant="secondary"
            busy={action.busy}
            onClick={() => {
              setPending(namedFor(s, recorded, false));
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
      {/* A Closed dealer is read-only: not even this read, since Twilio refusing the keys there changes the connection. */}
      {!readOnly && (
        <>
          <p className={styles.muted}>Loading the list asks Twilio about every service and its numbers, so it can take a while. It is read only when you ask.</p>
          <div className={styles.actions}>
            <Button variant="secondary" busy={query.isFetching} onClick={load}>
              {list === undefined ? "Load the dealer's messaging services" : "Load the list again"}
            </Button>
          </div>
        </>
      )}
      {query.isFetching && <Spinner label="Reading the dealer's messaging services from Twilio" />}
      {error !== null && !query.isFetching && <AdoptionListError tenantId={tenantId} error={error} />}
      {list !== undefined && (
        <>
          {list.truncated && (
            <p className={styles.line}>
              The list was cut short: the dealer's account has more services, or a service has more numbers, than DealerDynamo reads. If the service
              you need is missing, ask the dealer to remove services they no longer use.
            </p>
          )}
          {listUnread && <p className={styles.line}>The table is from the last time the list could be read. Load the list again to connect a service.</p>}
          <Table columns={columns} rows={list.services} rowKey={(s) => s.sid} caption="The dealer's messaging services" empty="The dealer's Twilio account has no messaging services." />
        </>
      )}
      {pending?.blocked !== undefined && (
        <Dialog
          title={`"${serviceName(pending.service)}" was not connected`}
          onClose={() => {
            setPending(undefined);
          }}
          footer={
            <Button
              variant="secondary"
              onClick={() => {
                setPending(undefined);
              }}
            >
              Back to the list
            </Button>
          }
        >
          {pending.blocked === "changed" && (
            <p className={styles.line}>
              The service's webhooks changed since the list was loaded, so nothing was connected and there is nothing to confirm. Load the list
              again and check the service.
            </p>
          )}
          {pending.blocked === "gone" && (
            <p className={styles.line}>The service is no longer in the dealer's Twilio account, so nothing was connected. Check with the dealer.</p>
          )}
          {pending.blocked === "notListed" && (
            <p className={styles.line}>
              The service is not in the list read just now, so nothing was connected. That list was cut short, so the service may still be in
              the dealer's Twilio account. Check with the dealer.
            </p>
          )}
          {pending.blocked === "unread" && (
            <>
              <p className={styles.line}>The list could not be read again. Nothing was connected.</p>
              <AdoptionListError tenantId={tenantId} error={pending.error} />
            </>
          )}
        </Dialog>
      )}
      {pending !== undefined && pending.blocked === undefined && (
        <ConfirmActionDialog
          title={`Connect "${serviceName(pending.service)}" for ${dealerName}?`}
          confirmLabel={pending.consent ? "Replace the webhooks and connect" : "Connect the service"}
          tone={pending.consent ? "danger" : "primary"}
          busy={action.busy || working}
          onClose={() => {
            setPending(undefined);
          }}
          onConfirm={() => void confirm()}
        >
          <p className={styles.line}>
            DealerDynamo checks the service, then changes only its two webhook addresses (incoming texts and delivery results) so they come to
            DealerDynamo. Nothing else in the dealer's Twilio account is changed. The texting registration steps are then marked done.
          </p>
          {pending.consent ? (
            <>
              {pending.foreign.length > 0 && (
                <p className={styles.line}>
                  Now {targetWords(pending.foreign)}. Connecting replaces {pending.foreign.length === 1 ? "that address" : "those addresses"}: that system
                  stops receiving this service's {pending.foreign.map((t) => t.receives).join(" and ")}. Do this only once the dealer has agreed.
                </p>
              )}
              {pending.ours.length > 0 && (
                <p className={styles.line}>
                  Now {targetWords(pending.ours)}, DealerDynamo's own address. It may belong to another DealerDynamo connection, for example another
                  dealer with keys to this Twilio account; that connection will stop receiving this service's{" "}
                  {pending.ours.map((t) => t.receives).join(" and ")}
                  {pending.ours.some((t) => t.receives === "incoming texts") ? ", including STOP messages" : ""}. Find out which connection uses it
                  before you confirm.
                </p>
              )}
            </>
          ) : (
            <>
              {pending.foreign.length + pending.ours.length > 0 && (
                <p className={styles.line}>
                  When the list was loaded, {targetWords([...pending.foreign, ...pending.ours])}
                  {pending.ours.length > 0 ? " (an address on DealerDynamo's own host may belong to another DealerDynamo connection)" : ""}.
                </p>
              )}
              <p className={styles.line}>
                The service's webhooks are checked when you connect. If an address points somewhere else, nothing is changed: you are told what it is
                and asked before it is replaced.
              </p>
            </>
          )}
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
