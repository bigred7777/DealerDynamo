import { useState } from "react";
import { Button, Table, type Column } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import styles from "../Onboarding.module.css";
import emailStyles from "./Email.module.css";
import { dmarcHost, dmarcValue, type DnsRecord } from "./ownDomain";

/** Where the DMARC check stands, from the domain's verify step (the server checks DMARC only after SendGrid finds the records). */
export type DmarcState = "found" | "missing" | "unavailable" | "notChecked";

const dmarcWords: Readonly<Record<DmarcState, string>> = {
  found: "Found",
  missing: "Not found",
  unavailable: "Could not be looked up: check again",
  notChecked: "Checked once the records above are found",
};

interface Row {
  key: string;
  type: string;
  host: string;
  value: string;
  state: string;
}

export interface DnsRecordsTableProps {
  domain: string;
  /** SendGrid's records for the domain, each with SendGrid's own state (as of its last check of the domain). */
  records: readonly DnsRecord[];
  dmarc: DmarcState;
}

/**
 * The DNS records the dealer must publish for its own domain: a real table (type, host, value, state) with a Copy button for each host
 * and each value, named for what it copies, and the DMARC record as its last row (the minimum DealerDynamo accepts). States are words.
 * A copy is said through the table's own polite announcer.
 */
export function DnsRecordsTable({ domain, records, dmarc }: DnsRecordsTableProps) {
  // Each copy is said, the same item twice too: the words alternate an invisible trailing space so the announcer hears a change.
  const [said, setSaid] = useState({ text: "", n: 0 });
  const say = (text: string) => {
    setSaid((previous) => ({ text, n: previous.n + 1 }));
  };
  const rows: Row[] = [
    ...records.map((r, i) => ({ key: `${String(i)}-${r.host}`, type: r.type.toUpperCase(), host: r.host, value: r.data, state: r.valid ? "Found" : "Not found yet" })),
    { key: "dmarc", type: "TXT", host: dmarcHost(domain), value: dmarcValue, state: dmarcWords[dmarc] },
  ];
  const copy = async (text: string, what: string) => {
    try {
      await navigator.clipboard.writeText(text);
      say(`Copied the ${what}.`);
    } catch {
      say("Copying did not work here. Select the text and copy it yourself.");
    }
  };
  const copyButton = (text: string, what: string) => (
    <Button
      variant="secondary"
      className={emailStyles.copy}
      aria-label={`Copy the ${what}`}
      onClick={() => {
        void copy(text, what);
      }}
    >
      Copy
    </Button>
  );
  const columns: Column<Row>[] = [
    { key: "type", header: "Type", cell: (r) => r.type },
    {
      key: "host",
      header: "Host",
      rowHeader: true,
      cell: (r) => (
        <>
          <span className={emailStyles.value}>{r.host}</span> {copyButton(r.host, `host ${r.host}`)}
        </>
      ),
    },
    {
      key: "value",
      header: "Value",
      cell: (r) => (
        <>
          <span className={emailStyles.value}>{r.value}</span> {copyButton(r.value, `value for ${r.host}`)}
        </>
      ),
    },
    { key: "state", header: "State", cell: (r) => r.state },
  ];
  return (
    <div className={styles.inputs}>
      <Table columns={columns} rows={rows} rowKey={(r) => r.key} caption={`DNS records for ${domain}`} empty="No records." />
      <ul className={styles.facts}>
        <li>
          The DMARC record ({dmarcHost(domain)}) is the minimum DealerDynamo accepts. A stricter policy the dealer already has (p=quarantine or
          p=reject) is fine. There must be exactly one DMARC record, on this exact domain.
        </li>
        <li>"Found" is what SendGrid saw the last time it checked the domain.</li>
      </ul>
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
        {said.n % 2 === 0 ? said.text : `${said.text}\u00a0`}
      </span>
    </div>
  );
}
