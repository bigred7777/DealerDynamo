import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { ApiError, reasonCodeOf } from "../../../api/problem";
import { Banner, Button, Spinner } from "../../../ui";
import styles from "../Onboarding.module.css";
import { ReasonLines } from "../ReasonLines";
import { useStepError } from "../reasonChannel";
import { connectionsKey } from "../useOnboarding";
import { useWizard } from "../wizardContext";
import { DnsRecordsTable, type DmarcState } from "./DnsRecordsTable";
import { useOwnDomainRecords } from "./ownDomain";

export interface DomainRecordsProps {
  tenantId: string;
  rooftopId: string | null;
  /** The unit's requested domain (from the onboarding). */
  domain: string;
  dmarc: DmarcState;
  /** A Closed dealer: nothing is read from SendGrid. */
  readOnly: boolean;
  /** Changes after each check of the domain the person ran: the records are read again then. */
  reload?: number | undefined;
}

/**
 * The unit's DNS records (`useOwnDomainRecords`): read once when the step is opened (and again for another domain), and again on
 * "Show the records again". A Closed dealer reads nothing. Errors as the adoption list's: a refused dealer key points to Keys (the
 * connections are read again), other codes their words, no answer "load again".
 */
export function DomainRecords({ tenantId, rooftopId, domain, dmarc, readOnly, reload = 0 }: DomainRecordsProps) {
  const { query, load } = useOwnDomainRecords(tenantId, rooftopId);
  const loadedFor = useRef<string | undefined>(undefined);
  const current = query.data?.domain === domain ? query.data : undefined;
  useEffect(() => {
    if (readOnly || current !== undefined || loadedFor.current === domain) return;
    loadedFor.current = domain;
    load();
  }, [readOnly, current, domain, load]);
  useEffect(() => {
    if (reload > 0 && !readOnly) load();
  }, [reload, readOnly, load]);
  if (readOnly) return <p className={styles.line}>The domain is {domain}. Its DNS records are not read for a closed dealer.</p>;
  return (
    <div className={styles.inputs}>
      {query.isError && !query.isFetching && <RecordsError tenantId={tenantId} error={query.error} />}
      {current !== undefined ? (
        <>
          {query.isError && !query.isFetching && <p className={styles.line}>The records below are from the last time they could be read.</p>}
          <DnsRecordsTable domain={domain} records={current.dnsRecords} dmarc={dmarc} />
        </>
      ) : (
        query.isFetching && <Spinner label="Reading the DNS records from SendGrid" />
      )}
      <div className={styles.actions}>
        <Button variant="secondary" busy={query.isFetching} onClick={load}>
          Show the records again
        </Button>
      </div>
    </div>
  );
}

function RecordsError({ tenantId, error }: { tenantId: string; error: unknown }) {
  const queryClient = useQueryClient();
  const wizard = useWizard();
  const describeStepError = useStepError();
  const code = error instanceof ApiError ? reasonCodeOf(error) : undefined;
  const keyRefused = code === "sendgrid-auth-failed";
  useEffect(() => {
    if (keyRefused) void queryClient.invalidateQueries({ queryKey: connectionsKey(tenantId) });
  }, [keyRefused, queryClient, tenantId]);
  return (
    <div className={styles.bannerWrap}>
      {keyRefused ? (
        <Banner
          tone="bad"
          title="SendGrid no longer accepts the dealer's key, so the records could not be read."
          action={
            wizard?.canSelectStep("EmailGroup", null, "own-email-keys") === true
              ? {
                  label: "Go to Keys",
                  onClick: () => {
                    wizard.selectStep("EmailGroup", null, "own-email-keys");
                  },
                }
              : undefined
          }
        >
          <p className={styles.line}>Email through this account stops until a working key is entered in the Keys step.</p>
        </Banner>
      ) : code !== undefined ? (
        <Banner tone="bad" title={describeStepError(code).title}>
          <ReasonLines code={code} />
        </Banner>
      ) : (
        <Banner tone="bad" title="The DNS records could not be read.">
          <p className={styles.line}>Nothing was changed. Try showing them again.</p>
        </Banner>
      )}
    </div>
  );
}
