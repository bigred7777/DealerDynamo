import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";
import { Button, Field, TextInput } from "../../../ui";
import { ActionOutcome } from "../ActionOutcome";
import { useActionStore } from "../actionStore";
import { ConfirmActionDialog } from "../ConfirmActionDialog";
import styles from "../Onboarding.module.css";
import { onboardingTabs } from "../stepCatalog";
import { StepPanel } from "../StepPanel";
import { useStepRun } from "../texting/useStepRun";
import type { ProvisioningView } from "../types";
import { DomainRecords } from "./DomainRecords";
import { checkOfRequestedDomain, dmarcStateOf, domainTrackOf, requestedDomain, verifyStepKey } from "./emailState";
import { ownDomainKey, useOwnDomainRecords, type OwnDomainRecords } from "./ownDomain";
import { blockedWords, type EmailStepProps } from "./stepProps";

const domainSchema = z.object({
  domain: z
    .string()
    .trim()
    .min(1, { error: "Enter the dealer's domain." })
    .max(200, { error: "Enter a domain of at most 200 characters." })
    .regex(/^(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z][A-Za-z0-9-]*[A-Za-z0-9]\.?$/, {
      error: "Enter a domain such as example.com, without https:// or a path.",
    }),
});
type DomainValues = z.input<typeof domainSchema>;

/** The server's words for a refused domain field (a code, or "Not valid."). */
function domainFieldError(message: string | undefined): string | undefined {
  if (message === undefined) return undefined;
  return message === "own-domain-is-platform-domain"
    ? "That is DealerDynamo's own domain. Enter the dealer's own domain."
    : "Enter a domain such as example.com, without https:// or a path.";
}

/**
 * "Request the dealer's domain" / "Request the store's domain" (`provisionEmailOwnDomain`, `{rooftopId?, domain}`): sets the domain up
 * in SendGrid and shows the DNS records it answers (also kept for the records table, so they show without another read). Once
 * requested: the domain and its records; until it is verified, "Use a different domain" requests another one (confirmed: the first
 * one's records are no longer used here, and the domain must be verified again). A verified domain cannot be changed here.
 */
export function DomainRequestStep({ tenantId, dealerName, step, ready, onRefresh, readOnly, unitName, blockedBy, mode }: EmailStepProps) {
  const queryClient = useQueryClient();
  const rooftopId = step.rooftopId;
  const isGroup = rooftopId === null;
  const domain = requestedDomain(ready.tracks, rooftopId);
  const actions = useActionStore();
  const checkedHere = actions.checkedDomain(verifyStepKey(rooftopId), domain ?? "");
  const verifiedStep = ready.tracks
    .find((t) => t.track === domainTrackOf(rooftopId))
    ?.units.find((u) => u.rooftopId === rooftopId)
    ?.steps.find((s) => s.step === "domain-verified");
  const verified = verifiedStep?.status === "Done";
  // "Use a different domain" is open for the domain it was opened on: once another domain is in place (this request, or someone
  // else's), it closes by itself.
  const records = useOwnDomainRecords(tenantId, rooftopId);
  const [editingFor, setEditingFor] = useState<string | undefined>(undefined);
  const editing = editingFor !== undefined && editingFor === domain;
  const {
    register,
    handleSubmit,
    reset,
    formState: { errors },
  } = useForm<DomainValues>({ resolver: zodResolver(domainSchema), defaultValues: { domain: "" } });
  const run = useStepRun({
    tenantId,
    step,
    send: (api, values: DomainValues) =>
      api.POST("/ops/tenants/{tenantId}/onboarding/email/own-domain", { params: { path: { tenantId } }, body: { rooftopId, domain: values.domain.trim() } }),
    // The answer's records are the table's too (no second read). Kept as soon as the answer comes, before the onboarding is read
    // again: the re-read shows the domain, and the records table must find them already there.
    onAnswer: (answer) => {
      // A domain requested now (even one checked before) starts unchecked: earlier checks were of an earlier request.
      if (answer.kind === "done") actions.forgetCheckedDomains(verifyStepKey(rooftopId));
      const view = answer.kind === "done" ? (answer.data as ProvisioningView | undefined) : undefined;
      if (view?.providerRef == null || view.dnsRecords == null) return;
      const cached = queryClient.getQueryData<OwnDomainRecords>(ownDomainKey(tenantId, rooftopId));
      if (cached?.domain === view.providerRef) return;
      const records: OwnDomainRecords = { rooftopId, domain: view.providerRef, dnsRecords: view.dnsRecords };
      queryClient.setQueryData(ownDomainKey(tenantId, rooftopId), records);
    },
  });
  const outcome = run.action.outcome?.outcome;
  // The field is emptied after a domain went through.
  const serial = run.action.outcome?.serial;
  const answeredDone = outcome?.kind === "done";
  useEffect(() => {
    if (!answeredDone || serial === undefined) return;
    reset({ domain: "" });
  }, [answeredDone, serial, reset]);
  const refusal = outcome?.kind === "refused" ? outcome : undefined;
  const fieldError = domainFieldError(refusal?.fieldErrors?.["domain"]?.[0]);
  const formShown = !readOnly && (domain === undefined || editing);
  const ask = () => {
    void handleSubmit((values) => {
      run.ask(values, domain !== undefined);
    })();
  };
  const accountWords = mode === "dealerOwned" ? "the dealer's own SendGrid account" : `${dealerName}'s SendGrid account (under DealerDynamo's)`;
  const pending = run.pending?.values.domain.trim().toLowerCase().replace(/\.$/, "") ?? "";

  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={formShown ? ask : undefined}
      runLabel={domain === undefined ? "Request the domain" : "Request this domain instead"}
      runBusy={run.action.busy}
      runUnavailable={domain === undefined ? blockedWords(blockedBy) : undefined}
      outcome={
        <ActionOutcome
          owner={{ track: step.definition.track, rooftopId, view: step.view }}
          outcome={run.action.outcome}
          onShown={run.action.shown}
          tracks={onboardingTabs.email}
          hasFieldErrors={fieldError !== undefined}
          doneText="The domain is set up in SendGrid. Give the dealer the DNS records below to publish, then verify the domain."
        />
      }
    >
      {domain !== undefined && (
        <>
          <p className={styles.line}>
            Domain for {isGroup ? `${unitName} (every store without a domain of its own)` : unitName}: {domain}
          </p>
          <DomainRecords tenantId={tenantId} records={records} domain={domain} dmarc={dmarcStateOf(checkOfRequestedDomain(ready.tracks, rooftopId, checkedHere))} readOnly={readOnly} />
          {!readOnly &&
            (verified ? (
              <p className={styles.muted}>The domain is verified. Changing a verified domain needs engineering.</p>
            ) : (
              !editing && (
                <div className={styles.actions}>
                  <Button
                    variant="secondary"
                    onClick={() => {
                      setEditingFor(domain);
                    }}
                  >
                    Use a different domain
                  </Button>
                </div>
              )
            ))}
        </>
      )}
      {formShown && (
        <form
          noValidate
          autoComplete="off"
          aria-label={domain === undefined ? "Domain" : "A different domain"}
          className={styles.inputs}
          onSubmit={(event) => {
            event.preventDefault();
            ask();
          }}
        >
          <Field
            label={domain === undefined ? "Domain" : "Different domain"}
            required
            help="The dealer's own domain, for example the one their website uses, such as example.com. Email is sent from addresses at it."
            error={errors.domain?.message ?? fieldError}
          >
            <TextInput autoComplete="off" spellCheck={false} {...register("domain")} />
          </Field>
          {domain !== undefined && (
            <div className={styles.actions}>
              <Button
                variant="secondary"
                onClick={() => {
                  reset({ domain: "" });
                  setEditingFor(undefined);
                }}
              >
                Cancel
              </Button>
            </div>
          )}
        </form>
      )}
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={run.pending.rerun ? `Use ${pending} instead of ${domain ?? ""}?` : `Set up ${pending} for ${unitName}?`}
          confirmLabel={run.pending.rerun ? "Use this domain instead" : "Set up the domain"}
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>
            DealerDynamo sets up {pending} in {accountWords} and shows the DNS records the dealer must publish. Nothing is published or changed in
            the dealer's DNS by this step.
          </p>
          {run.pending.rerun ? (
            <>
              <p className={styles.line}>
                {pending} replaces {domain} here. The DNS records for {domain} are no longer used for {isGroup ? "the dealer" : unitName}: the dealer
                can remove them from their DNS. They stay set up in SendGrid.
              </p>
              <p className={styles.line}>The dealer must publish the new records, and the domain must be verified again.</p>
              {verifiedStep?.lastError != null && (
                <p className={styles.line}>The last check was of {domain}. The new domain has not been checked yet; its first check is confirmed again.</p>
              )}
            </>
          ) : (
            <p className={styles.line}>No email is sent from it until it is verified.</p>
          )}
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
