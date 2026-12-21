import { useEffect, useRef, useState, type SubmitEvent } from "react";
import { Link, useLocation, useNavigate } from "react-router";
import { ApiError } from "../../../api/problem";
import { paths } from "../../../app/paths";
import { useAuth } from "../../../app/useAuth";
import { Button, DateInput, ErrorState, Field, Pager, Pill, Select, Spinner, Table, type Column, type Tone } from "../../../ui";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { crmErrorMessage } from "../crmProblems";
import { formatDayLong, formatStoreDateTime } from "../crmTime";
import type { LeadListItem } from "../crmTypes";
import { customerWords } from "../customers/customerWords";
import {
  allowedFilters,
  anyFilter,
  arrivalFilters,
  dayRangeProblem,
  defaultLeadFilters,
  isNewAndMine,
  leadStatuses,
  presetFrom,
  type AssignedFilter,
  type LeadFilters,
} from "./leadListParams";
import { useLeadList } from "./leadQueries";
import type { LeadStatus } from "./leadTransitions";
import { leadWords } from "./leadWords";
import styles from "./LeadsPage.module.css";

const words = leadWords.list;
const tone: Record<LeadStatus, Tone> = { New: "info", Working: "info", Converted: "good", Duplicate: "neutral", Bad: "neutral", Lost: "neutral" };
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/** An open lead nobody has answered: My day's "new leads waiting for you" are the New ones of these, assigned to the person. */
const notAnswered = (row: LeadListItem) => (row.status === "New" || row.status === "Working") && row.firstResponseAt === null;

function columnsFor(zone: string): Column<LeadListItem>[] {
  return [
    {
      key: "customer",
      header: words.customer,
      rowHeader: true,
      cell: (row) => (
        <Link to={paths.crm.lead(row.id)} className={styles.wrap}>
          {row.customerDisplayName === null || row.customerDisplayName.trim() === "" ? customerWords.noName : row.customerDisplayName}
        </Link>
      ),
    },
    { key: "source", header: words.source, cell: (row) => <span className={styles.wrap}>{row.leadSourceName}</span> },
    { key: "type", header: words.type, cell: (row) => words.typeName[row.type] },
    {
      key: "status",
      header: words.status,
      cell: (row) => (
        <span className={styles.statusCell}>
          <Pill tone={tone[row.status]}>{leadWords.statusName[row.status]}</Pill>
          {notAnswered(row) && <span className={styles.muted}>{words.notAnswered}</span>}
        </span>
      ),
    },
    { key: "received", header: words.received, cell: (row) => formatStoreDateTime(row.receivedAt, zone) },
    {
      key: "assigned",
      header: words.assignedTo,
      cell: (row) => (row.assignedUserId === null ? words.nobodyRow : (row.assignedUserDisplayName ?? leadWords.nameUnavailable)),
    },
  ];
}

/**
 * The selected store's leads (design 5.2 screen 2, `/crm/leads`, `lead.read` at the selected store): customer, source, type, status,
 * received (the store's clock) and who has each, newest first, 25 to a page; filters for status, who has them ("Nobody" only with
 * `lead.assign` at the store) and the store days they arrived on, applied with "Show leads" (one read per decision). Filters and the
 * page are kept in this page's state and the area's memory only (Back from a lead shows the same list), never in the address, storage
 * or history state. My day's "See all" link brings "New and mine" in its address once; the page applies it and takes it out of the
 * address. Rows are linked by the lead's id; open leads nobody has answered are marked, so the list and My day agree.
 */
export function LeadsPage() {
  const { store, can, canAnywhere, storeZone, leadFilters } = useCrmArea();
  const location = useLocation();
  const navigate = useNavigate();
  const auth = useAuth();
  const canAssign = can("lead.assign");
  // What the list shows (applied) and what the form holds (typed). My day's link replaces what was kept; what was kept for another
  // store starts from page 1 with what this store allows (Task 14 review I1).
  const [arrival] = useState(() => {
    const preset = presetFrom(location.search);
    return preset === undefined ? arrivalFilters(leadFilters.read(), store.rooftopId, canAssign) : { filters: allowedFilters(preset, canAssign), dropped: false };
  });
  const [applied, setApplied] = useState<LeadFilters>(arrival.filters);
  const [typed, setTyped] = useState<LeadFilters>(applied);
  const [dayError, setDayError] = useState<string | undefined>(undefined);
  // The store "Nobody" was dropped for (the person cannot see unassigned leads there), said until they filter again.
  const [droppedAt, setDroppedAt] = useState<string | undefined>(arrival.dropped ? store.name : undefined);
  const [forStore, setForStore] = useState(store.rooftopId);
  const statusRef = useRef<HTMLSelectElement>(null);
  const toRef = useRef<HTMLInputElement>(null);

  // Another store: its own list from page 1, the same filters, less "Nobody" where the person may not use it (adjusted during render).
  if (!same(forStore, store.rooftopId)) {
    setForStore(store.rooftopId);
    const next = allowedFilters({ ...applied, page: 1 }, canAssign);
    setDroppedAt(next.assigned !== applied.assigned ? store.name : undefined);
    setApplied(next);
    setTyped((current) => allowedFilters(current, canAssign));
  }

  // The filters are kept in memory as they change (never anywhere else).
  useEffect(() => {
    leadFilters.keep({ storeId: store.rooftopId, filters: applied });
  }, [applied, leadFilters, store.rooftopId]);

  // My day's link (or any address with values) is taken out of the address once read: nothing about the list stays there.
  useEffect(() => {
    if (location.search !== "") void navigate(paths.crm.leads, { replace: true });
  }, [location.search, navigate]);

  const list = useLeadList(store.rooftopId, applied, storeZone);
  const gone = list.error instanceof ApiError && list.error.status === 404;
  // A 404 means the person lost lead.read at the store a moment ago: read who they are again, once per store, so the area can follow
  // (Task 14 review m6: another store lost later in the same visit is read again too).
  const recheckedFor = useRef<string | undefined>(undefined);
  useEffect(() => {
    if (!gone || recheckedFor.current === store.rooftopId) return;
    recheckedFor.current = store.rooftopId;
    void auth.refresh();
  }, [gone, auth, store.rooftopId]);

  const apply = (next: LeadFilters) => {
    setApplied(next);
    setTyped(next);
    setDroppedAt(undefined);
  };

  const onShow = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (dayRangeProblem(typed.from, typed.to) !== undefined) {
      setDayError(words.dayOrder);
      toRef.current?.focus();
      return;
    }
    setDayError(undefined);
    apply(allowedFilters({ ...typed, page: 1 }, canAssign));
  };

  const clear = () => {
    setDayError(undefined);
    apply(defaultLeadFilters);
    statusRef.current?.focus();
  };

  const data = list.data;
  // Task 15 review I2: a kept page past the end (leads left the filter since) moves back to the last page that has any.
  if (data !== undefined && data.items.length === 0 && data.total > 0 && applied.page > 1) {
    const last = Math.max(1, Math.ceil(data.total / data.pageSize));
    if (last !== applied.page) setApplied((current) => ({ ...current, page: last }));
  }
  let body;
  if (data === undefined) {
    body = list.isError ? (
      <ErrorState title={words.failed} detail={gone ? words.gone(store.name) : crmErrorMessage(list.error)} onRetry={() => void list.refetch()} />
    ) : (
      <Spinner label={words.loading} showLabel />
    );
  } else if (data.total === 0) {
    // No match is said by the status line; an empty store says so here.
    body = anyFilter(applied) ? null : <p className={styles.note}>{words.none(store.name)}</p>;
  } else {
    body = (
      <>
        <p className={styles.note}>{words.order}</p>
        <Table columns={columnsFor(storeZone)} rows={data.items} rowKey={(row) => row.id} caption={words.caption(store.name)} empty={null} />
        <Pager
          page={data.page}
          pageSize={data.pageSize}
          total={data.total}
          busy={list.isFetching && list.isPlaceholderData}
          label={words.pages}
          focusWhenGone={() => statusRef.current}
          onPage={(page) => {
            setApplied((current) => ({ ...current, page }));
          }}
        />
      </>
    );
  }

  const status = data === undefined ? "" : data.total === 0 ? (anyFilter(applied) ? words.noMatch : "") : words.count(data.total);
  const assignedChoices: { value: AssignedFilter; label: string }[] = [
    { value: "", label: words.anyone },
    { value: "me", label: words.me },
    ...(canAssign ? [{ value: "unassigned" as const, label: words.nobody }] : []),
  ];

  return (
    <div className={styles.page}>
      <CrmPageHeader
        title={words.title}
        actions={
          canAnywhere("lead.write") ? (
            <Link to={paths.crm.newLead} className={styles.newLink}>
              {words.newLead}
            </Link>
          ) : undefined
        }
      />
      <form aria-label={words.filters} className={styles.filters} onSubmit={onShow} noValidate>
        <div className={styles.filter}>
          <Field label={words.status}>
            <Select
              ref={statusRef}
              value={typed.status}
              onChange={(event) => {
                const value = event.target.value;
                setTyped((current) => ({ ...current, status: leadStatuses.find((s) => s === value) ?? "" }));
              }}
            >
              <option value="">{words.allStatuses}</option>
              {leadStatuses.map((s) => (
                <option key={s} value={s}>
                  {leadWords.statusName[s]}
                </option>
              ))}
            </Select>
          </Field>
        </div>
        <div className={styles.filter}>
          <Field label={words.assignedTo} help={canAssign ? words.nobodyHelp : undefined}>
            <Select
              value={typed.assigned}
              onChange={(event) => {
                const value = event.target.value;
                setTyped((current) => ({ ...current, assigned: assignedChoices.find((c) => c.value === value)?.value ?? "" }));
              }}
            >
              {assignedChoices.map((choice) => (
                <option key={choice.value} value={choice.value}>
                  {choice.label}
                </option>
              ))}
            </Select>
          </Field>
        </div>
        <div className={styles.dayFilter}>
          <Field label={words.from}>
            <DateInput
              value={typed.from}
              echo={typed.from === "" ? undefined : formatDayLong(typed.from)}
              onChange={(event) => {
                const from = event.target.value;
                setTyped((current) => ({ ...current, from }));
              }}
            />
          </Field>
        </div>
        <div className={styles.dayFilter}>
          <Field label={words.to} error={dayError}>
            <DateInput
              ref={toRef}
              value={typed.to}
              echo={typed.to === "" ? undefined : formatDayLong(typed.to)}
              onChange={(event) => {
                const to = event.target.value;
                setTyped((current) => ({ ...current, to }));
              }}
            />
          </Field>
        </div>
        <div className={styles.filterButtons}>
          <Button variant="secondary" type="submit">
            {words.show}
          </Button>
          {anyFilter(applied) && (
            <Button variant="link" onClick={clear}>
              {words.clear}
            </Button>
          )}
        </div>
      </form>
      {droppedAt !== undefined && <p className={styles.note}>{words.noUnassigned(droppedAt)}</p>}
      {isNewAndMine(applied) && <p className={styles.note}>{words.mine}</p>}
      {/* Always present, so a new list's outcome is announced; empty (and out of the flow) while it loads. */}
      <p role="status" className={styles.status} data-testid="leads-status">
        {status}
      </p>
      {body}
    </div>
  );
}
