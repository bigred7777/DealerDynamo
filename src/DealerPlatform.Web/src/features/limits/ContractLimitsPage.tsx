import { useCallback, useEffect, useId, useState, type ReactNode } from "react";
import { ApiError } from "../../api/problem";
import { systemNow } from "../../app/clock";
import { formatDate, formatPeriodDate, formatUtcDate } from "../../app/dates";
import { Banner, Button, ErrorState, ProgressBar, Spinner, Table, type Column } from "../../ui";
import shared from "../../ui/shared.module.css";
import { useDealer, useDealerPage, useDealerTenantId } from "../dealers/useDealer";
import { CancelScheduledChange } from "./CancelScheduledChange";
import { limitDefinition, type LimitGroup } from "./limitCatalog";
import { LimitChangeForm } from "./LimitChangeForm";
import {
  buildLimitTables,
  channelHasConnection,
  formatMonth,
  formatNumber,
  formatValue,
  lowerFirst,
  scheduledChanges,
  scheduledChangeText,
  usageWarnings,
  type LimitRow,
  type LimitTables,
  type UsageLine,
  type UsageWarning,
} from "./limitRows";
import styles from "./ContractLimitsPage.module.css";
import { useContractLimits } from "./useContractLimits";

export interface ContractLimitsPageProps {
  /** The current instant, read when a change starting "today" is saved. Tests fix it; the app leaves it out. */
  now?: (() => Date) | undefined;
}

type PanelRequest = { kind: "change"; key: string; rooftopId: string | null; openerId: string } | { kind: "cancel"; periodId: string; openerId: string };
type Panel = PanelRequest & { serial: number };


const sections: { group: LimitGroup | "other"; title: string }[] = [
  { group: "texting", title: "Texting" },
  { group: "email", title: "Email" },
  { group: "allowance", title: "At the allowance" },
  { group: "other", title: "Other" },
];

const channelWords = { Sms: "Texting", Email: "Email" } as const;

/** Whether a read failure is worth "Try again" (server error or no answer), not a 4xx. */
const retryable = (error: unknown) => !(error instanceof ApiError) || error.status >= 500;

function capitalized(text: string): string {
  return text.charAt(0).toUpperCase() + text.slice(1);
}

/** "Usage is for December 2026, the current month." for the usage lines of one table, or undefined when it has none. */
function monthNote(rows: LimitRow[]): string | undefined {
  const months = [...new Set(rows.flatMap((r) => r.usage.map((l) => formatMonth(l.periodStart))).filter((m) => m !== ""))];
  if (months.length === 0) return undefined;
  if (months.length === 1) return `Usage is for ${months[0] ?? ""}, the current month.`;
  return `Usage is for each store's current month: ${months.join(" or ")}.`;
}

function where(line: UsageLine): string {
  return line.rooftopId === null ? "for messages not tied to a store" : `at ${line.label}`;
}

function UsageItem({ line, unit }: { line: UsageLine; unit: string }) {
  if (line.percent === undefined || line.allowance === null) {
    return <li className={styles.usageItem}>{`${line.label}: no limit, ${formatNumber(line.units)} used`}</li>;
  }
  const words = `${formatNumber(line.units)} used, ${String(line.percent)}%${line.level === "bad" ? ". At the allowance" : ""}`;
  return (
    <li className={styles.usageItem}>
      {/* The bar's own name says the same for screen readers. */}
      <span className={styles.usageStore} aria-hidden="true">
        {line.label}
      </span>
      <ProgressBar
        value={line.units}
        max={line.allowance}
        label={`${capitalized(unit)} used this month ${where(line)}`}
        valueText={words}
        tone={line.dealerOwned || line.level === "ok" ? "info" : line.level}
      />
      {line.dealerOwned && <p className={styles.muted}>Usage is counted but never blocked.</p>}
    </li>
  );
}

/**
 * The Contract limits tab of a dealer's page (inside `DealerLayout`, which owns the h1, the tab's h2 and the closed banner): what
 * the dealer's contract allows. Three tables as in the mockup (texting, email, at the allowance; plus "Other" for a key this console
 * does not know, shown with its raw key), each row the value in effect for one limit at one level (the whole group, or a store's
 * own value as its own row), with when it took effect ("Default" when no period applies). Monthly allowances show each store's use
 * this month (`getTenantUsage`: one line per store the row governs, rounded-down percentages, "At the allowance" in words at 100%),
 * and a warning banner for each store at 80% or more with "Raise the allowance" (which opens the change panel on the level that
 * governs that store). A dealer-owned channel's bar says usage is counted but never blocked, and never warns.
 *
 * "Scheduled changes" lists the periods that start later, each with Cancel. One panel at a time (`LimitChangeForm` or
 * `CancelScheduledChange`) opens on the page below the table or item it belongs to; closing it returns focus to the button that
 * opened it. For a Closed dealer everything is shown and nothing can be changed. Headings start at h3; the tab never moves focus
 * on navigation and sets no title.
 */
export function ContractLimitsPage({ now = systemNow }: ContractLimitsPageProps) {
  const tenantId = useDealerTenantId();
  const { tenant, rooftops, isClosed } = useDealer(tenantId);
  const { today } = useDealerPage();
  const { entitlements, usage, connections, consentSources } = useContractLimits(tenantId);
  const idPrefix = useId();
  const scheduledHeadingId = `${idPrefix}-scheduled`;
  const [panel, setPanel] = useState<Panel | undefined>(undefined);
  const [panelBusy, setPanelBusy] = useState(false);
  const [focusTarget, setFocusTarget] = useState<{ id: string; serial: number } | undefined>(undefined);
  const [scheduledNotice, setScheduledNotice] = useState<{ id: number; text: string } | undefined>(undefined);

  useEffect(() => {
    if (focusTarget === undefined) return;
    const target = document.getElementById(focusTarget.id) ?? document.getElementById(scheduledHeadingId);
    target?.focus();
  }, [focusTarget, scheduledHeadingId]);

  const returnFocus = useCallback((id: string) => {
    setFocusTarget((previous) => ({ id, serial: (previous?.serial ?? 0) + 1 }));
  }, []);
  const onBusyChange = useCallback((busy: boolean) => {
    setPanelBusy(busy);
  }, []);

  if (tenant === undefined) return null;

  const buttonId = (rowId: string) => `${idPrefix}-change-${rowId}`;
  const open = (next: PanelRequest) => {
    if (panelBusy) return; // a save is under way in the open panel
    setScheduledNotice(undefined);
    setPanel((previous) => ({ ...next, serial: (previous?.serial ?? 0) + 1 }));
  };
  const closePanel = () => {
    if (panel === undefined) return;
    setPanel(undefined);
    setPanelBusy(false);
    returnFocus(panel.openerId);
  };

  if (entitlements.isPending) {
    return (
      <div className={styles.loading}>
        <Spinner label="Loading contract limits" />
      </div>
    );
  }
  // The error state only when there is nothing to show: a failed refresh keeps the tables (and any open panel) with a warning.
  if (entitlements.isError && entitlements.data === undefined) {
    const forbidden = entitlements.error instanceof ApiError && entitlements.error.status === 403;
    return (
      <ErrorState
        headingLevel={3}
        title="The contract limits could not be loaded."
        detail={
          forbidden
            ? "You do not have access to this dealer's contract limits. If you think you should, ask whoever manages staff accounts."
            : "Nothing was changed."
        }
        onRetry={
          retryable(entitlements.error)
            ? () => {
                void entitlements.refetch();
              }
            : undefined
        }
      />
    );
  }

  const list = entitlements.data;
  const refreshWarning = !entitlements.isError
    ? undefined
    : entitlements.error instanceof ApiError && entitlements.error.status === 403
      ? "You no longer have access to this dealer's contract limits, so what is shown may be out of date."
      : "The contract limits could not be refreshed, so what is shown may be out of date.";
  const tables: LimitTables = buildLimitTables(list, rooftops, usage.data ?? []);
  const warnings = usageWarnings(tables);
  const scheduled = scheduledChanges(list);
  // The scheduled change a cancel panel is open for is gone (it started, or someone else cancelled it): close the panel and say so.
  if (panel?.kind === "cancel" && !scheduled.some((p) => p.id === panel.periodId)) {
    setPanel(undefined);
    setPanelBusy(false);
    setScheduledNotice((previous) => ({ id: (previous?.id ?? 0) + 1, text: "That change is no longer scheduled." }));
    setFocusTarget((previous) => ({ id: scheduledHeadingId, serial: (previous?.serial ?? 0) + 1 }));
  }
  const blocksEssentialAt = (rooftopId: string | null) => {
    const own = tables.allowance.find((r) => r.key === "allowance.blockEssential" && r.rooftopId === rooftopId);
    const group = tables.allowance.find((r) => r.key === "allowance.blockEssential" && r.rooftopId === null);
    return (own ?? group)?.value === "true";
  };

  const accountLock = (channel: "Sms" | "Email"): string | undefined => {
    if (connections.isPending) return "Checking the connections.";
    if (connections.isError) return "Could not check this channel's connections, so it cannot be changed here right now.";
    return channelHasConnection(connections.data, channel) ? "Set during onboarding. Changing it needs engineering." : undefined;
  };

  /**
   * The Account row once its channel has a connection: the connection, not the contract value, decides whose account is used. Its
   * value is shown as it is; this line says what the connections are.
   */
  const connectionDecides = (row: LimitRow): string | undefined => {
    const definition = row.definition;
    if (definition?.account === undefined || connections.data === undefined) return undefined;
    const ofChannel = connections.data.filter((c) => c.channel === definition.account);
    if (ofChannel.length === 0) return undefined;
    const dealer = ofChannel.some((c) => c.ownership === "Dealer");
    const platform = ofChannel.some((c) => c.ownership === "Platform");
    const words = dealer && platform ? "the dealer's own account for some stores, managed by DealerDynamo for others" : dealer ? "the dealer's own account" : "managed by DealerDynamo";
    return `The connection decides: currently ${words}.`;
  };

  /** Why a scheduled change cannot be cancelled here, or undefined when it can. */
  const cancelBlocked = (period: { key: string }): string | undefined => {
    const definition = limitDefinition(period.key);
    if (definition === undefined) return "This limit is not known to this console, so the change cannot be cancelled here.";
    if (definition.account !== undefined) return accountLock(definition.account);
    return undefined;
  };

  const changeCell = (row: LimitRow): ReactNode => {
    const definition = row.definition;
    if (isClosed || definition === undefined) return null;
    if (definition.unsupported === true) return <span className={styles.muted}>Cannot be changed yet.</span>;
    if (definition.account !== undefined) {
      const lock = accountLock(definition.account);
      if (lock !== undefined) return <span className={styles.muted}>{lock}</span>;
    }
    const id = buttonId(row.id);
    return (
      <Button
        id={id}
        variant="secondary"
        aria-disabled={panelBusy ? true : undefined}
        onClick={() => {
          open({ kind: "change", key: row.key, rooftopId: row.rooftopId, openerId: id });
        }}
      >
        Change{" "}
        <span className={shared.visuallyHidden}>
          {`${lowerFirst(definition.label)} for ${row.rooftopId === null ? "the whole group" : row.appliesTo}`}
        </span>
      </Button>
    );
  };

  const valueCell = (row: LimitRow): ReactNode => {
    const unit = row.definition?.allowance?.unit;
    const consentCount = row.key === "sms.allowThirdPartyLeadConsent" && row.rooftopId === null ? consentSources.data : undefined;
    return (
      <div className={styles.value}>
        <span>{formatValue(row.definition, row.value)}</span>
        {connectionDecides(row) !== undefined && <span className={styles.muted}>{connectionDecides(row)}</span>}
        {consentCount !== undefined && (
          <span className={styles.muted}>{consentCount === 1 ? "1 approved lead source" : `${formatNumber(consentCount)} approved lead sources`}</span>
        )}
        {unit !== undefined && row.usage.length > 0 && (
          <ul className={styles.usage} aria-label={`Use this month, ${row.appliesTo}`}>
            {row.usage.map((line) => (
              <UsageItem key={line.rooftopId ?? "none"} line={line} unit={unit} />
            ))}
          </ul>
        )}
      </div>
    );
  };

  const columns: Column<LimitRow>[] = [
    {
      key: "limit",
      header: "Limit",
      rowHeader: true,
      cell: (row) => (
        <>
          <span className={styles.limitName}>{row.definition?.label ?? row.key}</span>
          <span className={styles.help}>{row.definition?.help ?? "Not known to this console. Ask engineering what it does."}</span>
        </>
      ),
    },
    { key: "value", header: "Value", cell: valueCell },
    { key: "appliesTo", header: "Applies to", cell: (row) => row.appliesTo },
    {
      key: "inEffect",
      header: "In effect",
      cell: (row) =>
        row.period === undefined
          ? row.definition === undefined
            ? "Not set"
            : "Default"
          : row.period.effectiveTo === null
            ? formatPeriodDate(row.period.effectiveFrom)
            : `${formatPeriodDate(row.period.effectiveFrom)} to ${formatPeriodDate(row.period.effectiveTo)}`,
    },
    { key: "change", header: "Change", hideHeader: true, cell: changeCell },
  ];

  const changePanel = (group: LimitGroup | "other"): ReactNode => {
    if (isClosed || panel?.kind !== "change") return null;
    const definition = limitDefinition(panel.key);
    if (definition?.group !== group) return null;
    return (
      <LimitChangeForm
        key={panel.serial}
        tenantId={tenantId}
        dealerName={tenant.name}
        limitKey={panel.key}
        definition={definition}
        rooftopId={panel.rooftopId}
        stores={rooftops}
        entitlements={list}
        today={today}
        now={now}
        onClose={closePanel}
        onSaved={closePanel}
        onBusyChange={onBusyChange}
      />
    );
  };

  const warningBanner = (warning: UsageWarning): ReactNode => {
    const { line, row, channel } = warning;
    const unit = row.definition?.allowance?.unit ?? "messages";
    const title =
      line.level === "bad"
        ? `${channelWords[channel]} is at the allowance ${where(line)} (${String(line.percent ?? 0)}%).`
        : `${channelWords[channel]} is at ${String(line.percent ?? 0)}% of this month's allowance ${where(line)}.`;
    const stops = blocksEssentialAt(line.rooftopId)
      ? `All ${unit} except STOP and HELP replies stop at ${formatNumber(line.allowance ?? 0)}.`
      : `Automated and marketing ${unit} stop at ${formatNumber(line.allowance ?? 0)}.`;
    return (
      <Banner
        key={`${channel}-${line.rooftopId ?? "none"}`}
        tone="warn"
        title={title}
        action={
          isClosed
            ? undefined
            : {
                label: `Raise the allowance ${line.rooftopId === null ? "for messages not tied to a store" : `for ${line.label}`}`,
                onClick: () => {
                  open({ kind: "change", key: row.key, rooftopId: row.rooftopId, openerId: buttonId(row.id) });
                },
              }
        }
      >
        {line.warnedAt !== null && <p className={styles.line}>{`The dealer's administrators were warned on ${formatDate(line.warnedAt)}.`}</p>}
        <p className={styles.line}>{stops}</p>
      </Banner>
    );
  };

  return (
    <div className={styles.page}>
      <p className={styles.line}>
        What the contract allows. Only DealerDynamo staff can change these. The dealer's administrators see the same list, read-only.
      </p>
      {isClosed && <p className={styles.line}>This dealer is closed, so its contract limits cannot be changed.</p>}
      {/* Always present, so the refresh warning below is announced when it appears (and only here). */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden} data-testid="limits-announcer">
        {refreshWarning ?? ""}
      </span>
      {refreshWarning !== undefined && (
        <Banner
          tone="warn"
          live={false}
          title={refreshWarning}
          action={
            retryable(entitlements.error)
              ? {
                  label: "Try again",
                  onClick: () => {
                    void entitlements.refetch();
                  },
                }
              : undefined
          }
        />
      )}
      {usage.isError && (
        <Banner
          tone="warn"
          title="This month's usage could not be loaded, so it is not shown."
          action={
            retryable(usage.error)
              ? {
                  label: "Try again",
                  onClick: () => {
                    void usage.refetch();
                  },
                }
              : undefined
          }
        />
      )}
      {warnings.map(warningBanner)}
      {sections.map(({ group, title }) => {
        const rows = tables[group];
        if (group === "other" && rows.length === 0) return null;
        const note = monthNote(rows);
        return (
          <section key={group} className={styles.section}>
            <h3 className={styles.heading}>
              {title}
            </h3>
            {note !== undefined && <p className={styles.muted}>{note}</p>}
            {group === "other" && (
              <p className={styles.muted}>Limits the server sent that this console does not know yet. They cannot be changed here.</p>
            )}
            <Table columns={columns} rows={rows} rowKey={(row) => row.id} caption={title} empty="No limits." />
            {changePanel(group)}
          </section>
        );
      })}
      <section className={styles.section}>
        <h3 id={scheduledHeadingId} tabIndex={-1} className={styles.heading}>
          Scheduled changes
        </h3>
        <p className={styles.muted}>A change can start on a future date, such as a contract renewal.</p>
        {/* Always present, so a notice below is announced when it appears. */}
        <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden} data-testid="scheduled-announcer">
          {scheduledNotice?.text ?? ""}
        </span>
        {/* Said through the announcer above only, so it is not spoken twice. */}
        {scheduledNotice !== undefined && <Banner key={scheduledNotice.id} tone="warn" title={scheduledNotice.text} live={false} />}
        {scheduled.length === 0 ? (
          <p className={styles.line}>No changes are scheduled.</p>
        ) : (
          <ul aria-label="Scheduled changes" className={styles.scheduled}>
            {scheduled.map((period) => {
              const label = limitDefinition(period.key)?.label ?? period.key;
              const id = `${idPrefix}-cancel-${period.id}`;
              const reason = period.reason.replace(/[.\s]+$/, "");
              const contractRef = period.contractRef.replace(/[.\s]+$/, "");
              return (
                <li key={period.id} className={styles.scheduledItem}>
                  <p className={styles.line}>{scheduledChangeText(period, rooftops)}</p>
                  <p className={styles.muted}>{`Reason: ${reason}. Contract reference: ${contractRef}.`}</p>
                  {!isClosed && cancelBlocked(period) !== undefined && <p className={styles.muted}>{cancelBlocked(period)}</p>}
                  {!isClosed && cancelBlocked(period) === undefined && (
                    <div>
                      <Button
                        id={id}
                        variant="secondary"
                        aria-disabled={panelBusy ? true : undefined}
                        onClick={() => {
                          open({ kind: "cancel", periodId: period.id, openerId: id });
                        }}
                      >
                        Cancel{" "}
                        <span className={shared.visuallyHidden}>
                          {`the change to ${lowerFirst(label)} on ${formatUtcDate(period.effectiveFrom)}`}
                        </span>
                      </Button>
                    </div>
                  )}
                  {!isClosed && panel?.kind === "cancel" && panel.periodId === period.id && (
                    <CancelScheduledChange
                      key={panel.serial}
                      tenantId={tenantId}
                      period={period}
                      entitlements={list}
                      stores={rooftops}
                      now={now}
                      onClose={closePanel}
                      onDone={() => {
                        setPanel(undefined);
                        setPanelBusy(false);
                        returnFocus(scheduledHeadingId);
                      }}
                      onRefused={(message) => {
                        setPanel(undefined);
                        setPanelBusy(false);
                        setScheduledNotice((previous) => ({ id: (previous?.id ?? 0) + 1, text: message }));
                        returnFocus(scheduledHeadingId);
                      }}
                      onBusyChange={onBusyChange}
                    />
                  )}
                </li>
              );
            })}
          </ul>
        )}
      </section>
    </div>
  );
}
