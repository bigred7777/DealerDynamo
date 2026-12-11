import { useCallback, useEffect, useId, useState, type ReactNode } from "react";
import { Link, useSearchParams } from "react-router";
import { ApiError } from "../../../api/problem";
import { systemNow } from "../../../app/clock";
import { formatTimeOfDay } from "../../../app/dates";
import { Banner, Button, ErrorState, Field, Select, Spinner, Table, type Column } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { lowerFirst, rowsByArea, type Store } from "../../settings/settingRows";
import { useAdminArea } from "../area/AdminAreaContext";
import { useAdminAreaPaths } from "../area/useAdminAreaPaths";
import { useAdminOverview } from "../area/useAdminOverview";
import { sessionEndReasonOf } from "../area/sessionEnd";
import { ReadFailed } from "../ReadFailed";
import { AdminClearStoreValue } from "./AdminClearStoreValue";
import { AdminSettingChangeForm } from "./AdminSettingChangeForm";
import { channelIncluded } from "../../shared/contract";
import { useAdminQuery } from "../area/useAdminQuery";
import { buildAdminRows, dealerLevelWords, type AdminSettingRow, type ClearKind, type ContractCheck } from "./adminSettingRows";
import { viewAsClearLine } from "./adminSettingWords";
import styles from "./AdminSettingsPage.module.css";
import { useSettingsAt } from "./useSettingsAt";

export interface AdminSettingsPageProps {
  /** The clock for which contract periods are in effect (tests pass a fixed one). */
  now?: () => Date;
}

type PanelRequest = { kind: "change" | "clear"; key: string; level: string | null; openerId: string };
type Panel = PanelRequest & { serial: number };

/** Whether a read failure is worth "Try again" (server error or no answer), not a 4xx. */
const retryable = (error: unknown) => !(error instanceof ApiError) || error.status >= 500;

/** The `store` parameter of the address when it is one of the dealer's stores (any letter case), else null. */
function storeFromQuery(value: string | null, stores: readonly Store[]): string | null {
  if (value === null) return null;
  return stores.find((s) => s.id.toLowerCase() === value.toLowerCase())?.id ?? null;
}

/** For a sending-hours setting: the other end of the window in use at this level, as a help sentence. */
function pairLine(row: AdminSettingRow, rows: readonly AdminSettingRow[], where: string): string | undefined {
  const other = row.key === "QuietHoursStart" ? "QuietHoursEnd" : row.key === "QuietHoursEnd" ? "QuietHoursStart" : undefined;
  const value = other === undefined ? undefined : rows.find((r) => r.key === other)?.view.value;
  if (value === undefined || value === null) return undefined;
  const at = where === "your whole group" ? "for your whole group" : `at ${where}`;
  return row.key === "QuietHoursStart"
    ? `Sending now ends at ${formatTimeOfDay(value)} ${at}, so the start must be before that.`
    : `Sending now starts at ${formatTimeOfDay(value)} ${at}, so the end must be after that.`;
}

/**
 * Messaging settings (`/admin/settings`, and `/view-as/:tenantId/settings` for staff): the dealer's settings for the whole group or,
 * with "Show settings for" (kept in the address as `?store=<id>`), for one store. Each row: the value, where it comes from in the
 * dealer's words, and Change for a setting the dealer may change (or a note: DealerDynamo sets it, it is set at the other level, the
 * contract limits it, or it is chosen elsewhere). A store's own value can be given up again ("Use the group's value again"), by the dealer
 * only: staff viewing as the dealer get one line pointing to the staff console instead. One panel at a time, below its table; closing it
 * returns focus to the button that opened it. A panel is never closed by a read in the background.
 *
 * Reads and writes go through the area (`useAdminQuery`, `useAdminMutation`), which adds what view-as mode needs. A refusal of the list
 * (403: no right to change settings; 404: a store the account cannot configure) is explained here: the shell does not handle it. The
 * shell renders the h1; headings start at h2; focus moves only for the person's own actions.
 */
export function AdminSettingsPage({ now = systemNow }: AdminSettingsPageProps) {
  const area = useAdminArea();
  const areaPaths = useAdminAreaPaths();
  const overview = useAdminOverview();
  const [searchParams, setSearchParams] = useSearchParams();
  const stores: Store[] = (overview.data?.rooftops ?? []).map((r) => ({ id: r.rooftopId, name: r.name }));
  const asked = searchParams.get("store");
  const level = storeFromQuery(asked, stores);
  const unknownStore = asked !== null && overview.data !== undefined && level === null;
  const list = useSettingsAt(level, overview.data !== undefined);
  // The contract decides the channel switches at a store (a store's own "off" never reads clamped). Per visit in dealer mode, as the other
  // pages read it; view-as keeps the area's five minutes (each read is audited).
  const entitlements = useAdminQuery("/api/admin/entitlements", {}, { enabled: level !== null, ...(area.mode === "dealer" ? { gcTime: 0 } : {}) });
  const idPrefix = useId();
  const [panel, setPanel] = useState<Panel | undefined>(undefined);
  const [panelBusy, setPanelBusy] = useState(false);
  const [focusTarget, setFocusTarget] = useState<{ id: string; serial: number } | undefined>(undefined);
  const [notice, setNotice] = useState<{ id: number; text: string } | undefined>(undefined);
  const [unknownNotice, setUnknownNotice] = useState(false);
  const noticeId = `${idPrefix}-notice`;
  // The level shown changed (the selector, Back and Forward): an open panel closes and the page is no longer busy.
  const [shownLevel, setShownLevel] = useState(level);
  if (shownLevel !== level) {
    setShownLevel(level);
    setPanel(undefined);
    setPanelBusy(false);
    setNotice(undefined);
  }
  if (unknownStore && !unknownNotice) setUnknownNotice(true);

  useEffect(() => {
    // A store that is not one of the dealer's: the whole group is shown, and the parameter leaves the address.
    if (!unknownStore) return;
    setSearchParams(
      (previous) => {
        const next = new URLSearchParams(previous);
        next.delete("store");
        return next;
      },
      { replace: true },
    );
  }, [unknownStore, setSearchParams]);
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

  if (overview.data === undefined) {
    if (overview.isError) return <ReadFailed title="Your settings could not be loaded" error={overview.error} onRetry={() => void overview.refetch()} />;
    return <Spinner label="Loading your settings" showLabel />;
  }

  const where = dealerLevelWords(level, stores);
  const storeName = level === null ? undefined : where;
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
    <Field label="Show settings for" help="A store's own value replaces your group's value at that store.">
      <Select
        value={level ?? ""}
        disabled={panelBusy}
        onChange={(event) => {
          const next = event.target.value;
          setPanel(undefined);
          setNotice(undefined);
          setUnknownNotice(false);
          setSearchParams(next === "" ? {} : { store: next });
        }}
        className={styles.selector}
      >
        <option value="">Whole group</option>
        {stores.map((store) => (
          <option key={store.id} value={store.id}>
            {store.name}
          </option>
        ))}
      </Select>
    </Field>
  );

  const contract: ContractCheck =
    entitlements.data !== undefined
      ? { state: "known", included: (channel) => channelIncluded(channel, entitlements.data, level, now()) }
      : entitlements.isError
        ? { state: "failed" }
        : { state: "loading" };
  const contractFailed = level !== null && contract.state === "failed";
  const rows = buildAdminRows(list.data ?? [], level, contract);
  const zone = rows.find((r) => r.key === "TimeZone")?.view.value ?? null;
  const buttonId = (kind: "change" | "clear", key: string) => `${idPrefix}-${kind}-${key}-${level ?? "group"}`;
  const noteId = (key: string) => `${idPrefix}-note-${key}-${level ?? "group"}`;
  const what = (row: AdminSettingRow) => `${lowerFirst(row.definition.name)} for ${where}`;

  const clearLabel = (kind: Exclude<ClearKind, null>) =>
    kind === "remove" ? "Remove this store's own setting" : kind === "default" ? "Use the default again" : "Use the group's value again";

  const actionCell = (row: AdminSettingRow): ReactNode => {
    const offer = row.offer;
    const changeId = buttonId("change", row.key);
    const clearId = buttonId("clear", row.key);
    const clearButton =
      offer.clear !== null && area.canClearStoreValues ? (
        <Button
          id={clearId}
          variant="secondary"
          aria-disabled={panelBusy ? true : undefined}
          onClick={() => {
            open({ kind: "clear", key: row.key, level, openerId: clearId });
          }}
        >
          {clearLabel(offer.clear)} <span className={shared.visuallyHidden}>{`for ${what(row)}`}</span>
        </Button>
      ) : undefined;
    if (offer.kind === "note") {
      return (
        <div className={styles.actionsCell}>
          <span id={noteId(row.key)} tabIndex={-1} className={styles.muted}>
            {offer.text}
            {offer.limitsLink === true && (
              <>
                {" "}
                <Link to={areaPaths.limits}>See your contract and limits</Link>
              </>
            )}
          </span>
          {clearButton}
        </div>
      );
    }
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
        {clearButton}
      </div>
    );
  };

  const columns: Column<AdminSettingRow>[] = [
    {
      key: "setting",
      header: "Setting",
      rowHeader: true,
      cell: (row) => (
        <>
          <span className={styles.settingName}>{row.definition.name}</span>
          <span className={styles.help}>{row.description}</span>
        </>
      ),
    },
    { key: "value", header: "Value", cell: (row) => <span className={row.definition.control.type === "text" ? styles.multiline : undefined}>{row.valueText}</span> },
    { key: "source", header: "Comes from", cell: (row) => row.sourceText },
    { key: "change", header: "Change", hideHeader: true, cell: actionCell },
  ];

  const panelFor = (areaRows: readonly AdminSettingRow[]): ReactNode => {
    if (panel === undefined || panel.level !== level) return null;
    const row = areaRows.find((r) => r.key === panel.key);
    if (row === undefined) return null;
    if (panel.kind === "change") {
      return (
        <AdminSettingChangeForm
          key={panel.serial}
          row={row}
          rooftopId={level}
          stores={stores}
          zone={zone}
          pairLine={pairLine(row, rows, where)}
          onClose={closePanel}
          onSaved={closePanel}
          onBusyChange={onBusyChange}
        />
      );
    }
    if (level === null || !area.canClearStoreValues) return null;
    return (
      <AdminClearStoreValue
        key={panel.serial}
        row={row}
        rooftopId={level}
        storeName={where}
        now={now}
        onClose={closePanel}
        onDone={() => {
          // The clear button goes with the store's own value: focus the row's Change button instead (or, where the row offers none,
          // the table's caption region is left alone and focus goes to the row's own note).
          setPanel(undefined);
          setPanelBusy(false);
          returnFocus(row.offer.kind === "change" ? buttonId("change", row.key) : noteId(row.key));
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

  let content: ReactNode;
  if (list.isPending) {
    content = <Spinner label="Loading your settings" showLabel />;
  } else if (list.isError && list.data === undefined) {
    const status = list.error instanceof ApiError && sessionEndReasonOf(list.error) === undefined ? list.error.status : undefined;
    if (status === 403) {
      content = (
        <ErrorState
          headingLevel={2}
          title="You cannot view or change messaging settings"
          detail="Your account does not have the right to change settings. If you think it should, ask the person who manages your DealerDynamo account."
        />
      );
    } else if (status === 404 && storeName !== undefined) {
      content = (
        <ErrorState
          headingLevel={2}
          title={`You cannot change settings for ${storeName}`}
          detail="Your account does not have the right to change settings at this store. Choose another store above, or ask the person who manages your DealerDynamo account."
        />
      );
    } else {
      content = <ReadFailed title="Your settings could not be loaded" error={list.error} onRetry={() => void list.refetch()} />;
    }
  } else {
    content = rowsByArea(rows).map(({ area: group, title, rows: areaRows }) => (
      <section key={group} className={styles.section}>
        <h2 className={styles.heading}>{title}</h2>
        <Table columns={columns} rows={areaRows} rowKey={(row) => row.key} caption={title} empty="No settings." />
        {panelFor(areaRows)}
      </section>
    ));
  }

  const refreshWarning =
    !list.isError || list.data === undefined
      ? undefined
      : list.error instanceof ApiError && list.error.status === 403
        ? "You no longer have access to these settings, so what is shown may be out of date."
        : "Your settings could not be refreshed, so what is shown may be out of date.";

  return (
    <div className={styles.page}>
      <p className={styles.line}>Settings for your whole group, or for one store. A change applies as soon as it is saved.</p>
      {selector}
      {unknownNotice && <p className={styles.line}>That store is not one of your stores, so your whole group is shown.</p>}
      {area.mode === "viewAs" && level !== null && <p className={styles.line}>{viewAsClearLine}</p>}
      {/* Always present, so the warning and notices below are announced when they appear (and only here). */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
        {refreshWarning ?? (contractFailed ? "We could not check your contract, so texting and email cannot be changed here right now." : undefined) ?? notice?.text ?? ""}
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
      {contractFailed && (
        <Banner
          tone="warn"
          live={false}
          title="We could not check your contract, so texting and email cannot be changed here right now."
          action={{
            label: "Try again",
            onClick: () => {
              void entitlements.refetch();
            },
          }}
        />
      )}
      {notice !== undefined && (
        <div id={noticeId} tabIndex={-1} className={styles.bannerWrap}>
          <Banner key={notice.id} tone="warn" live={false} title={notice.text} />
        </div>
      )}
      {content}
    </div>
  );
}
