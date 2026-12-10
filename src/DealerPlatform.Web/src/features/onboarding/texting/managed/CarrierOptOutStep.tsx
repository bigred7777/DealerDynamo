import { CopyButton } from "../../../auth/CopyButton";
import styles from "../../Onboarding.module.css";
import { StepPanel } from "../../StepPanel";
import type { Connection } from "../../types";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { supportRequest } from "./carrierOptOut";

/** The subaccount id in a managed connection's config, when it has one. */
function subaccountOf(connection: Connection | undefined): string | undefined {
  const config = connection?.config;
  if (typeof config !== "object" || config === null || !("subaccountSid" in config)) return undefined;
  const value: unknown = config.subaccountSid;
  return typeof value === "string" && value !== "" ? value : undefined;
}

/**
 * "Carrier opt-out" (manual; `setOnboardingStep` `SmsBrand/carrier-optout` Done with a reason): done once either Twilio Support has
 * confirmed that the subaccount's own STOP handling is off, or the unit's connection is set so that Twilio answers STOP and the CRM
 * does not (`providerHandlesStopReply`, shown read-only: this console cannot change it yet).
 */
export function CarrierOptOutStep({ tenantId, step, ready, onRefresh, readOnly, unitName, blockedBy }: TextingStepProps) {
  const connection = ready.connections.find(
    (c) => c.provider === "Twilio" && c.channel === "Sms" && c.ownership === "Platform" && c.rooftopId === step.rooftopId && c.status !== "Disabled",
  );
  const subaccount = subaccountOf(connection);
  const request = supportRequest(subaccount);
  const stopReply = connection?.providerHandlesStopReply;
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      manual={{
        tenantId,
        unavailable: blockedWords(blockedBy),
        reasonHelp: "Give the Twilio Support ticket number, or say that the connection lets Twilio answer STOP.",
        confirmation: (
          <p className={styles.line}>
            Marking this done confirms that {unitName} will not answer STOP twice: either Twilio Support confirmed its own STOP handling is off, or the
            connection lets Twilio answer STOP and the CRM does not.
          </p>
        ),
      }}
    >
      <p className={styles.line}>Mark this done once one of these is true:</p>
      <ol className={styles.facts}>
        <li>
          Twilio Support has confirmed that STOP, START and HELP handling is switched off for this Twilio account. Send them this request:
        </li>
      </ol>
      <blockquote className={styles.quote}>{request}</blockquote>
      {!readOnly && <CopyButton label="Copy the request" text={request} />}
      <ol className={styles.facts} start={2}>
        <li>
          Twilio keeps answering STOP itself, and the connection is set so the CRM does not answer too. The connection's setting now:{" "}
          {connection === undefined
            ? "there is no Twilio connection for this registration yet."
            : stopReply === true
              ? "Twilio answers STOP; the CRM does not."
              : "the CRM answers STOP."}{" "}
          This console cannot change that setting yet; engineering changes it through the staff API.
        </li>
      </ol>
    </StepPanel>
  );
}
