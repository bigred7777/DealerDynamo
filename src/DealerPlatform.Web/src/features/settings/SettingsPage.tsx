import { useCallback, useEffect, useId, useState, type ReactNode } from "react";
import { Link, useSearchParams } from "react-router";
import { ApiError } from "../../api/problem";
import { paths } from "../../app/paths";
import { Banner, Button, ErrorState, Field, Select, Spinner, Table, type Column } from "../../ui";
import shared from "../../ui/shared.module.css";
import { useDealer, useDealerTenantId } from "../dealers/useDealer";
import { ClearStoreValue } from "./ClearStoreValue";
import { LeadSourcesPanel } from "./LeadSourcesPanel";
import { SettingChangeForm } from "./SettingChangeForm";
import { buildSettingRows, formatValue, lowerFirst, rowsByArea, sourceWords, tierWords, type SettingRow } from "./settingRows";
import styles from "./SettingsPage.module.css";
import { useSettingsList } from "./useSettings";

type PanelRequest = { kind: "change" | "clear"; key: string; level: string | null; openerId: string };
type Panel = PanelRequest & { serial: number };

/** Whether a read failure is worth "Try again" (server error or no answer), not a 4xx. */
const retryable = (error: unknown) => !(error instanceof ApiError) || error.status >= 500;

/** The store parameter of the address, when it is one of this dealer's stores; anything else is ignored (the whole group). */
function storeFromQuery(value: string | null, stores: readonly { id: string }[]): string | null {
  if (value === null) return null;
  return stores.find((s) => s.id.toLowerCase() === value.toLowerCase())?.id ?? null;
}

/**
 * The Settings tab of a dealer's page (inside `DealerLayout`, which owns the h1, the tab's h2 and the closed banner). "Show settings
 * for" chooses the whole group or one store; the choice is kept in the address (`?store=<id>`, left out for the whole group) so a link
 * reproduces the view, and changing it adds a history entry. The settings are grouped by area, each row with its value, where the
 * value comes from (Default, Group, the store, or off because it is not in the contract), who may change it, and Change (and, for a
 * store's own value, "Clear back to the group value"). One panel at a time opens below its table; closing it returns focus to the
 * button that opened it. Below: the approved third-party lead sources (`LeadSourcesPanel`).
 *
 * Everything goes through the `/ops` endpoints as the signed-in staff member, never the dealer's own settings endpoints. For a Closed
 * dealer everything is shown and nothing can be changed. Headings start at h3; the tab never moves focus on navigation.
 */
export function SettingsPage() {
  const tenantId = useDealerTenantId();
  const { tenant, rooftops, isClosed } = useDealer(tenantId);
  const [searchParams, setSearchParams] = useSearchParams();
  const level = storeFromQuery(searchParams.get("store"), rooftops);
  const list = useSettingsList(tenantId, level);
  const groupList = useSettingsList(tenantId, null);
  const idPrefix = useId();
  const [panel, setPanel] = useState<Panel | undefined>(undefined);
  const [panelBusy, setPanelBusy] = useState(false);
  const [focusTarget, setFocusTarget] = useState<{ id: string; serial: number } | undefined>(undefined);
  const [notice, setNotice] = useState<{ id: number; text: string } | undefined>(undefined);
  const noticeId = `${idPrefix}-notice`;
  // The level shown (the address's store, or the whole group). When it changes, by the selector or by Back and Forward, any open panel
  // closes and the page is no longer busy: a panel never comes back, or takes focus, because of history navigation.
  const [shownLevel, setShownLevel] = useState(level);
  if (shownLevel !== level) {
    setShownLevel(level);
    setPanel(undefined);
    setPanelBusy(false);
    setNotice(undefined);
  }

  useEffect(() => {
    if (focusTarget === undefined) return;
    document.getElementById(focusTarget.id)?.focus();
  }, [focusTarget]);
  const returnFocus = useCallback((id: string) => {
    setFocusTarget((previous) => ({ id, serial: (previous?.serial ?? 0) + 1 }));
  }, []);
  const onBusyChange = useCallback((busy: boolean) => {
    setPanelBusy(busy);
  }, []);

  if (tenant === undefined) return null;

  const storeName = (id: string | null) => (id === null ? undefined : rooftops.find((s) => s.id === id)?.name);
  const open = (next: PanelRequest) => {
    if (panelBusy) return;
    setNotice(undefined);
    setPanel((previous) => ({ ...next, serial: (previous?.serial ?? 0) + 1 }));
  };
  const closePanel = () => {
    if (panel === undefined) return;
    setPanel(undefined);
    setPanelBusy(false);
    returnFocus(panel.openerId);
  };

  const selector = (
    <Field label="Show settings for" help="A store's own value replaces the group value at that store.">
      <Select
        value={level ?? ""}
        disabled={panelBusy}
        onChange={(event) => {
          const next = event.target.value;
          setPanel(undefined);
          setNotice(undefined);
          setSearchParams(next === "" ? {} : { store: next });
        }}
        className={styles.selector}
      >
        <option value="">Whole group</option>
        {rooftops.map((store) => (
          <option key={store.id} value={store.id}>
            {store.name}
          </option>
        ))}
      </Select>
    </Field>
  );

  const intro = (
    <>
      <p className={styles.line}>
        The dealer's settings. You change them as yourself, not as the dealer, and every change is recorded with your name and a reason.
      </p>
      {isClosed && <p className={styles.line}>This dealer is closed, so its settings cannot be changed.</p>}
    </>
  );

  const rows = buildSettingRows(list.data ?? [], level, isClosed);
  const groupTimeZone = groupList.data?.find((v) => v.key === "TimeZone")?.value ?? null;
  // The row a panel is open for may no longer offer that action (someone cleared the store's value): close the panel.
  const panelRow = panel === undefined || panel.level !== level ? undefined : rows.find((r) => r.key === panel.key);
  const panelStillApplies =
    panelRow !== undefined && panelRow.action.kind === "change" && (panel?.kind === "change" || panelRow.action.canClear);
  if (list.data !== undefined && panel !== undefined && panel.level === level && !panelStillApplies && !panelBusy) {
    setPanel(undefined);
    setNotice((previous) => ({ id: (previous?.id ?? 0) + 1, text: "That setting has changed and can no longer be changed that way here. Check the value now shown." }));
    returnFocus(noticeId);
  }

  const buttonId = (kind: "change" | "clear", key: string) => `${idPrefix}-${kind}-${key}-${level ?? "group"}`;
  const what = (row: SettingRow) => `${row.known ? lowerFirst(row.definition.name) : row.definition.name} for ${level === null ? "the whole group" : (storeName(level) ?? "this store")}`;

  const actionCell = (row: SettingRow): ReactNode => {
    const action = row.action;
    if (action.kind === "none") return null;
    if (action.kind === "note") {
      return (
        <span className={styles.muted}>
          {action.text}
          {action.limitsLink === true && (
            <>
              {" "}
              <Link to={paths.dealerLimits(tenantId)}>See Contract limits</Link>
            </>
          )}
        </span>
      );
    }
    const changeId = buttonId("change", row.key);
    const clearId = buttonId("clear", row.key);
    return (
      <div className={styles.actionsCell}>
        <Button
          id={changeId}
          variant="secondary"
          aria-disabled={panelBusy ? true : undefined}
          onClick={() => {
            open({ kind: "change", key: row.key, level, openerId: changeId });
          }}
        >
          Change <span className={shared.visuallyHidden}>{what(row)}</span>
        </Button>
        {action.canClear && (
          <Button
            id={clearId}
            variant="secondary"
            aria-disabled={panelBusy ? true : undefined}
            onClick={() => {
              open({ kind: "clear", key: row.key, level, openerId: clearId });
            }}
          >
            {row.definition.scope === "Rooftop" ? "Clear back to the default" : "Clear back to the group value"}{" "}
            <span className={shared.visuallyHidden}>{`for ${what(row)}`}</span>
          </Button>
        )}
      </div>
    );
  };

  const columns: Column<SettingRow>[] = [
    {
      key: "setting",
      header: "Setting",
      rowHeader: true,
      cell: (row) => (
        <>
          <span className={styles.settingName}>{row.definition.name}</span>
          <span className={styles.help}>{row.definition.description}</span>
        </>
      ),
    },
    {
      key: "value",
      header: "Value",
      cell: (row) => <span className={row.definition.control.type === "text" ? styles.multiline : undefined}>{formatValue(row.definition, row.view.value)}</span>,
    },
    { key: "source", header: "Comes from", cell: (row) => sourceWords(row.source, storeName(level)) },
    { key: "tier", header: "Who can change it", cell: (row) => tierWords(row.definition) },
    { key: "change", header: "Change", hideHeader: true, cell: actionCell },
  ];

  const panelFor = (areaRows: readonly SettingRow[]): ReactNode => {
    if (isClosed || panel === undefined || panel.level !== level || !panelStillApplies) return null;
    const row = areaRows.find((r) => r.key === panel.key);
    if (row === undefined) return null;
    if (panel.kind === "change") {
      return (
        <SettingChangeForm
          key={panel.serial}
          tenantId={tenantId}
          row={row}
          rooftopId={level}
          stores={rooftops}
          groupTimeZone={groupTimeZone}
          onClose={closePanel}
          onSaved={closePanel}
          onBusyChange={onBusyChange}
        />
      );
    }
    if (level === null) return null;
    return (
      <ClearStoreValue
        key={panel.serial}
        tenantId={tenantId}
        row={row}
        rooftopId={level}
        storeName={storeName(level) ?? "This store"}
        fallback={groupList.data?.find((v) => v.key === row.key)}
        onClose={closePanel}
        onDone={() => {
          // The Clear button goes with the store's own value: focus its Change button instead.
          setPanel(undefined);
          setPanelBusy(false);
          returnFocus(buttonId("change", row.key));
        }}
        onGone={(message) => {
          setPanel(undefined);
          setPanelBusy(false);
          setNotice((previous) => ({ id: (previous?.id ?? 0) + 1, text: message }));
          returnFocus(noticeId);
        }}
        onBusyChange={onBusyChange}
      />
    );
  };

  const tables = (
    <>
      {rowsByArea(rows).map(({ area, title, rows: areaRows }) => (
        <section key={area} className={styles.section}>
          <h3 className={styles.heading}>{title}</h3>
          {area === "other" && <p className={styles.muted}>Settings the server sent that this console does not know yet.</p>}
          <Table columns={columns} rows={areaRows} rowKey={(row) => row.key} caption={title} empty="No settings." />
          {panelFor(areaRows)}
        </section>
      ))}
    </>
  );

  let content: ReactNode;
  if (list.isPending) {
    content = (
      <div className={styles.loading}>
        <Spinner label="Loading settings" />
      </div>
    );
  } else if (list.isError && list.data === undefined) {
    const forbidden = list.error instanceof ApiError && list.error.status === 403;
    content = (
      <ErrorState
        headingLevel={3}
        title="The settings could not be loaded."
        detail={forbidden ? "You do not have access to this dealer's settings. If you think you should, ask whoever manages staff accounts." : "Nothing was changed."}
        onRetry={
          retryable(list.error)
            ? () => {
                void list.refetch();
              }
            : undefined
        }
      />
    );
  } else {
    content = tables;
  }

  const refreshWarning = !list.isError || list.data === undefined
    ? undefined
    : list.error instanceof ApiError && list.error.status === 403
      ? "You no longer have access to this dealer's settings, so what is shown may be out of date."
      : "The settings could not be refreshed, so what is shown may be out of date.";

  return (
    <div className={styles.page}>
      {intro}
      {selector}
      {/* Always present, so the warning and notices below are announced when they appear (and only here). */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden} data-testid="settings-announcer">
        {refreshWarning ?? notice?.text ?? ""}
      </span>
      {refreshWarning !== undefined && (
        <Banner
          tone="warn"
          live={false}
          title={refreshWarning}
          action={
            retryable(list.error)
              ? {
                  label: "Try again",
                  onClick: () => {
                    void list.refetch();
                  },
                }
              : undefined
          }
        />
      )}
      {notice !== undefined && (
        <div id={noticeId} tabIndex={-1} className={styles.bannerWrap}>
          <Banner key={notice.id} tone="warn" live={false} title={notice.text} />
        </div>
      )}
      {content}
      <LeadSourcesPanel tenantId={tenantId} readOnly={isClosed} />
    </div>
  );
}
