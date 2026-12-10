import { useQueryClient } from "@tanstack/react-query";
import { Button, Spinner, Table, type Column } from "../../../../ui";
import shared from "../../../../ui/shared.module.css";
import { useDealer } from "../../../dealers/useDealer";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { brandUnitOf } from "../../onboardingModel";
import { configValue, dealerConnectionOf } from "../../onboardingStatus";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { formatPhone } from "../forms";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { useStepRun } from "../useStepRun";
import { AdoptionListError } from "./AdoptionListError";
import { adoptionKey, useAdoptionList, type AdoptionList, type AdoptionNumber } from "./adoption";

/**
 * Bring-your-own "Choose number" (`adoptSmsNumber`, `{rooftopId, phoneNumberSid}`): one of the numbers in the dealer's connected
 * messaging service becomes the store's. Nothing is bought. The numbers come from the adoption list (loaded on request, shared with
 * "Choose messaging service"); a number another store already uses (`assignedRooftopId`) is shown disabled with that store's name.
 * Confirmed; a first run reads the onboarding again and sends nothing once the store has its number.
 */
export function OwnNumberStep({ tenantId, step, ready, onRefresh, readOnly, unitName, blockedBy, unavailable }: TextingStepProps) {
  const queryClient = useQueryClient();
  const rooftopId = step.rooftopId;
  const { rooftops } = useDealer(tenantId);
  const brandUnit = rooftopId === null ? null : brandUnitOf(ready.tracks, rooftopId);
  const connection = dealerConnectionOf(ready.connections, brandUnit);
  const serviceSid = configValue(connection, "messagingServiceSid");
  const { query, load } = useAdoptionList(tenantId, brandUnit);
  const run = useStepRun({
    tenantId,
    step,
    send: async (api, number: AdoptionNumber) => {
      const result = await api.POST("/ops/tenants/{tenantId}/onboarding/sms/adopt-number", {
        params: { path: { tenantId } },
        body: { rooftopId, phoneNumberSid: number.sid },
      });
      if (result.response.ok && rooftopId !== null) {
        // The list now says this store uses the number (it is not read from Twilio again for that).
        queryClient.setQueryData<AdoptionList>(adoptionKey(tenantId, brandUnit), (list) =>
          list === undefined
            ? list
            : { ...list, services: list.services.map((s) => ({ ...s, numbers: s.numbers.map((n) => (n.sid === number.sid ? { ...n, assignedRooftopId: rooftopId } : n)) })) },
        );
      }
      return result;
    },
  });
  const done = step.status.state === "done";
  const service = query.data?.services.find((s) => s.sid === serviceSid);
  const chosen = step.view?.providerRef ?? null;
  const chosenNumber = service?.numbers.find((n) => n.sid === chosen);
  const storeName = (id: string) => rooftops.find((r) => r.id === id)?.name ?? "another store";
  const cannotRun = unavailable ?? blockedWords(blockedBy);
  const canChoose = !readOnly && !done && cannotRun === undefined;

  const columns: Column<AdoptionNumber>[] = [
    { key: "number", header: "Number", rowHeader: true, cell: (n) => (n.e164 === null ? "Not a phone number" : formatPhone(n.e164)) },
    {
      key: "use",
      header: "Used by",
      cell: (n) =>
        n.assignedRooftopId === undefined || n.assignedRooftopId === null ? "No store yet" : n.assignedRooftopId === rooftopId ? `${unitName} (this store)` : storeName(n.assignedRooftopId),
    },
    {
      key: "action",
      header: "Action",
      hideHeader: true,
      cell: (n) => {
        if (!canChoose) return null;
        const usedElsewhere = n.assignedRooftopId != null && n.assignedRooftopId !== rooftopId;
        const label = n.e164 === null ? "this number" : formatPhone(n.e164);
        return (
          <>
            <Button
              variant="secondary"
              disabled={usedElsewhere || n.e164 === null}
              busy={run.action.busy}
              onClick={() => {
                run.ask(n);
              }}
            >
              Use this number{" "}
              <span className={shared.visuallyHidden}>
                {label} for {unitName}
              </span>
            </Button>
            {usedElsewhere && <span className={styles.muted}> Already used by {storeName(n.assignedRooftopId ?? "")}.</span>}
          </>
        );
      },
    },
  ];

  const pendingNumber = run.pending?.values;
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      runUnavailable={done ? undefined : cannotRun}
      outcome={
        <ActionOutcome
          outcome={run.action.outcome}
          owner={{ track: step.definition.track, rooftopId, view: step.view }}
          onShown={run.action.shown}
          tracks={onboardingTabs.texting}
          doneText={`${unitName} now texts from the chosen number.`}
        />
      }
    >
      {done && (
        <p className={styles.line}>
          {unitName} texts from{" "}
          {chosenNumber?.e164 != null ? formatPhone(chosenNumber.e164) : chosen === null ? "a number of the dealer's service" : `the number whose Twilio id ends in ${chosen.slice(-4)}`}.
        </p>
      )}
      {!done && (
        <>
          {!readOnly && (
            <>
              <p className={styles.muted}>The numbers come from the dealer's connected messaging service in Twilio. Reading them can take a while.</p>
              <div className={styles.actions}>
                <Button variant="secondary" busy={query.isFetching} onClick={load}>
                  {query.data === undefined ? "Load the numbers" : "Load the numbers again"}
                </Button>
              </div>
            </>
          )}
          {query.isFetching && <Spinner label="Reading the numbers from Twilio" />}
          {query.isError && !query.isFetching && <AdoptionListError tenantId={tenantId} error={query.error} />}
          {query.data !== undefined && service === undefined && (
            <p className={styles.line}>The connected messaging service is not in the list. Load the numbers again, or check "Choose messaging service".</p>
          )}
          {service !== undefined && (
            <>
              {service.numbersTruncated && <p className={styles.line}>The list was cut short: the service has more numbers than DealerDynamo reads.</p>}
              <Table columns={columns} rows={service.numbers} rowKey={(n) => n.sid} caption="Numbers of the dealer's messaging service" empty="The service has no numbers." />
            </>
          )}
        </>
      )}
      {pendingNumber !== undefined && (
        <ConfirmActionDialog
          title={`Use ${pendingNumber.e164 === null ? "this number" : formatPhone(pendingNumber.e164)} for ${unitName}?`}
          confirmLabel="Use this number"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>{unitName} texts from this number, which stays in the dealer's own Twilio account. Nothing is bought.</p>
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
