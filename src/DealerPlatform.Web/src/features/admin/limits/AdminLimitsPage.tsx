import { systemNow } from "../../../app/clock";
import { formatDate } from "../../../app/dates";
import { useId, type ReactNode } from "react";
import { Spinner, Table, type Column } from "../../../ui";
import { useAdminArea } from "../area/AdminAreaContext";
import { useAdminOverview } from "../area/useAdminOverview";
import { useAdminQuery } from "../area/useAdminQuery";
import { ReadFailed } from "../ReadFailed";
import styles from "./AdminLimitsPage.module.css";
import { buildDealerLimits, rowInEffect, rowValue, storesOf, thirdPartyConsentOff, type DealerLimitRow } from "./limitsModel";

export interface AdminLimitsPageProps {
  /** The clock for which contract periods are in effect or scheduled (tests pass a fixed one). */
  now?: () => Date;
}

const sections = [
  { group: "texting", title: "Texting" },
  { group: "email", title: "Email" },
  { group: "allowance", title: "At the allowance" },
  { group: "other", title: "Other" },
] as const;

export const closingLine = "These come from your contract. To change them, talk to DealerDynamo.";
export const approvalMeaning =
  "Leads from these sources can get automated and marketing texts on the consent the source collected, when the source sent proof of that consent and your contract allows third-party lead consent. Third-party consent from a source not on this list does not count.";
export const consentOffLine = "Your contract does not allow third-party lead consent at the moment, so this list has no effect.";

type LeadSource = { leadSourceId: string; leadSourceName: string; approvedAt: string };

const leadSourceColumns: Column<LeadSource>[] = [
  { key: "name", header: "Lead source", rowHeader: true, cell: (s) => s.leadSourceName },
  { key: "approved", header: "Approved on", cell: (s) => formatDate(s.approvedAt) },
];

/** A named section (a landmark, so axe finds every line in one) with its h2. */
function Card({ title, children }: { title: string; children: ReactNode }) {
  const headingId = useId();
  return (
    <section className={styles.card} aria-labelledby={headingId}>
      <h2 id={headingId} className={styles.heading}>
        {title}
      </h2>
      {children}
    </section>
  );
}

/**
 * The dealer's contract limits and approved lead sources (`/admin/limits`, and `/view-as/:tenantId/limits` for staff), read-only:
 * the limits in effect, grouped and worded as the staff console words them (Texting, Email, At the allowance, Other for a key the
 * app does not know, by its code), store limits named by store, then the scheduled changes with their start day, then the approved
 * lead sources with the day each was approved. No change controls, contract references or reasons. One read of each per visit in
 * dealer mode (view-as keeps the area's five minutes); no Refresh, no polling. The shell renders the h1; headings start at h2; focus
 * never moves.
 */
export function AdminLimitsPage({ now = systemNow }: AdminLimitsPageProps) {
  const area = useAdminArea();
  // Dealer mode: nothing kept after the page closes, so each visit reads. View-as: the hook's five minutes (each read is audited).
  const perVisit = area.mode === "dealer" ? { gcTime: 0 } : {};
  const overview = useAdminOverview();
  const entitlements = useAdminQuery("/api/admin/entitlements", {}, perVisit);
  const leadSources = useAdminQuery("/api/admin/lead-sources", {}, perVisit);

  if (overview.data === undefined) {
    if (overview.isError) {
      return <ReadFailed title="Your contract limits could not be loaded" error={overview.error} onRetry={() => void overview.refetch()} />;
    }
    return <Spinner label="Loading your contract limits" showLabel />;
  }
  if (entitlements.isPending || leadSources.isPending) {
    return <Spinner label="Loading your contract limits" showLabel />;
  }

  const stores = storesOf(overview.data.rooftops);
  const channels = overview.data.channels;
  const at = now();
  const limits = entitlements.data === undefined ? undefined : buildDealerLimits(entitlements.data, stores, at);

  const columns: Column<DealerLimitRow>[] = [
    { key: "limit", header: "Limit", rowHeader: true, cell: (row) => row.definition?.label ?? row.key },
    { key: "value", header: "Value", cell: (row) => rowValue(row, channels) },
    { key: "appliesTo", header: "Applies to", cell: (row) => row.appliesTo },
    { key: "inEffect", header: "In effect", cell: (row) => rowInEffect(row, channels) },
  ];

  return (
    <div className={styles.page}>
      {limits === undefined ? (
        <ReadFailed title="Your contract limits could not be loaded" error={entitlements.error} onRetry={() => void entitlements.refetch()} />
      ) : (
        <>
          {sections.map(({ group, title }) => {
            const rows = limits.tables[group];
            if (group === "other" && rows.length === 0) return null;
            return (
              <Card key={group} title={title}>
                {group === "other" && <p className={styles.muted}>Limits we do not have a name for yet, shown by their code.</p>}
                <Table columns={columns} rows={rows} rowKey={(row) => row.id} caption={`${title} limits`} empty="No limits." />
              </Card>
            );
          })}
          <Card title="Scheduled changes">
            {limits.scheduled.length === 0 ? (
              <p className={styles.line}>No changes are scheduled.</p>
            ) : (
              <ul aria-label="Scheduled changes" className={styles.list}>
                {limits.scheduled.map((change) => (
                  <li key={change.id} className={styles.line}>
                    {change.text}
                  </li>
                ))}
              </ul>
            )}
            <p className={styles.line}>{closingLine}</p>
          </Card>
        </>
      )}
      <Card title="Approved lead sources">
        {leadSources.data === undefined ? (
          <ReadFailed
            headingLevel={3}
            title="Your approved lead sources could not be loaded"
            error={leadSources.error}
            onRetry={() => void leadSources.refetch()}
          />
        ) : (
          <>
            <p className={styles.line}>{approvalMeaning}</p>
            {entitlements.data !== undefined && thirdPartyConsentOff(entitlements.data, stores, at) && <p className={styles.line}>{consentOffLine}</p>}
            {leadSources.data.length === 0 ? (
              <p className={styles.line}>None yet</p>
            ) : (
              <Table columns={leadSourceColumns} rows={leadSources.data} rowKey={(s) => s.leadSourceId} caption="Your approved lead sources" empty="None yet" />
            )}
          </>
        )}
      </Card>
    </div>
  );
}
