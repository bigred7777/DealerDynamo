import { useEffect, useId, useRef, useState, type ReactNode, type SubmitEvent } from "react";
import { ApiError, problemType } from "../../../api/problem";
import { Banner, Button, DateInput, ErrorState, Field, ProgressBar, Spinner, Table, type Column } from "../../../ui";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { crmErrorMessage } from "../crmProblems";
import { formatDay, formatDayLong, formatStoreTime, storeToday } from "../crmTime";
import type { CrmDashboard } from "../crmTypes";
import { formatCount, formatMinutes, personName, ratesOf, type Rate } from "./dashboardFormat";
import {
  arrivalRange,
  defaultDashboardRange,
  quickOf,
  quickRange,
  quickRanges,
  rangeProblem,
  rangeShown,
  rangeToKeep,
  type DashboardRange,
  type RangeProblem,
} from "./dashboardRange";
import { useDashboard } from "./useDashboard";
import { dashboardWords as words } from "./dashboardWords";
import styles from "./DashboardPage.module.css";

type Source = CrmDashboard["bySource"][number];
type Person = CrmDashboard["bySalesperson"][number];

const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();
const problemWords: Record<RangeProblem["problem"], string> = {
  missing: words.chooseDay,
  order: words.dayOrder,
  tooLong: words.tooLong,
  future: words.future,
};

const sourceColumns: Column<Source>[] = [
  { key: "source", header: words.source, rowHeader: true, cell: (row) => (row.name.trim() === "" ? words.unnamedSource : row.name) },
  { key: "leads", header: words.leads, align: "end", cell: (row) => formatCount(row.leads) },
  { key: "sold", header: words.sold, align: "end", cell: (row) => formatCount(row.sold) },
];

const personColumns: Column<Person>[] = [
  { key: "person", header: words.person, rowHeader: true, cell: (row) => personName(row.displayName) },
  { key: "leads", header: words.leads, align: "end", cell: (row) => formatCount(row.leads) },
  { key: "calls", header: words.calls, align: "end", cell: (row) => formatCount(row.calls) },
  { key: "emails", header: words.emails, align: "end", cell: (row) => formatCount(row.emails) },
  { key: "texts", header: words.texts, align: "end", cell: (row) => formatCount(row.texts) },
  { key: "appointmentsSet", header: words.appointmentsSet, align: "end", cell: (row) => formatCount(row.appointmentsSet) },
  { key: "sold", header: words.sold, align: "end", cell: (row) => formatCount(row.sold) },
];

/** One figure: its name, the value in words and numbers, what it counts (and, for a rate within 0 to 100, a bar). */
function Figure({ name, value, detail, means, bar }: { name: string; value: string; detail?: string | undefined; means: string; bar?: number | undefined }) {
  return (
    <div className={styles.figure}>
      <dt className={styles.name}>{name}</dt>
      {/* With a bar, the bar announces the value and its counts once (Task 16 review m2), so the large value is shown only. */}
      <dd className={styles.value} aria-hidden={bar !== undefined ? true : undefined}>
        {value}
      </dd>
      {/* With a bar, only the counts are shown beside it; without one, they are on their own line. */}
      {bar !== undefined ? (
        <dd className={styles.bar}>
          <ProgressBar value={bar} max={100} label={name} valueText={detail === undefined ? value : `${value}, ${detail}`} shownText={detail ?? value} />
        </dd>
      ) : (
        detail !== undefined && <dd className={styles.detail}>{detail}</dd>
      )}
      <dd className={styles.means}>{means}</dd>
    </div>
  );
}

/** A rate: the server's percentage with its counts and (when `bar`) a bar, or the words for nothing to divide. */
function RateFigure({ name, rate, means, bar }: { name: string; rate: Rate; means: string; bar: boolean }) {
  return rate.kind === "none" ? (
    <Figure name={name} value={rate.text} means={means} />
  ) : (
    <Figure name={name} value={rate.text} detail={rate.detail} means={means} bar={bar ? rate.percent : undefined} />
  );
}

function Group({ title, children }: { title: string; children: ReactNode }) {
  const headingId = useId();
  return (
    <section aria-labelledby={headingId} className={styles.group}>
      <h2 id={headingId} className={styles.heading}>
        {title}
      </h2>
      <dl className={styles.figures}>{children}</dl>
    </section>
  );
}

/** The figures and the two tables of one answer. */
function Figures({ figures, storeName }: { figures: CrmDashboard; storeName: string }) {
  const rates = ratesOf(figures);
  const minutes = (value: number | null) => (value === null ? words.noResponsesYet : formatMinutes(value));
  const sourcesId = useId();
  const peopleId = useId();
  return (
    <>
      <Group title={words.leadsHeading}>
        <Figure name={words.leads} value={formatCount(figures.leads)} means={words.leadsMeans} />
        <Figure name={words.duplicates} value={formatCount(figures.duplicates)} means={words.duplicatesMeans} />
        <Figure name={words.median} value={minutes(figures.firstResponse.medianMinutes)} means={words.medianMeans} />
        <Figure name={words.average} value={minutes(figures.firstResponse.averageMinutes)} means={words.averageMeans} />
        <RateFigure name={words.within} rate={rates.within} means={words.withinMeans} bar />
        <Figure name={words.noResponse} value={formatCount(figures.firstResponse.noResponse)} means={words.noResponseMeans} />
      </Group>
      <Group title={words.appointmentsHeading}>
        <Figure name={words.appointmentsSet} value={formatCount(figures.appointments.set)} means={words.appointmentsSetMeans} />
        <Figure name={words.showed} value={formatCount(figures.appointments.shown)} means={words.showedMeans} />
        <RateFigure name={words.showRate} rate={rates.show} means={words.showRateMeans} bar />
      </Group>
      <Group title={words.salesHeading}>
        <Figure name={words.sold} value={formatCount(figures.sold)} means={words.soldMeans} />
        <Figure name={words.lost} value={formatCount(figures.lost)} means={words.lostMeans} />
        <RateFigure name={words.closeRate} rate={rates.close} means={words.closeRateMeans} bar={false} />
      </Group>
      <p className={styles.note}>{words.rounding}</p>
      <section aria-labelledby={sourcesId} className={styles.tableGroup}>
        <h2 id={sourcesId} className={styles.heading}>
          {words.bySource}
        </h2>
        <Table columns={sourceColumns} rows={figures.bySource} rowKey={(row) => row.leadSourceId} caption={words.bySourceCaption(storeName)} empty={words.bySourceNone} />
        <p className={styles.note}>{words.bySourceNote}</p>
      </section>
      <section aria-labelledby={peopleId} className={styles.tableGroup}>
        <h2 id={peopleId} className={styles.heading}>
          {words.byPerson}
        </h2>
        <p className={styles.note}>{words.byPersonNote}</p>
        <Table columns={personColumns} rows={figures.bySalesperson} rowKey={(row) => row.userId} caption={words.byPersonCaption(storeName)} empty={words.byPersonNone} />
      </section>
    </>
  );
}

/**
 * The Store dashboard (design 5.2 screen 10, `/crm/dashboard`, `lead.read` and `report.read` at the selected store; the route's guard
 * shows the area's not-found page to anyone else): the server's figures for the selected store over store days, each with what it
 * counts, and by source and by person. The days are the store's month to date at first; quick choices or From and To change them,
 * checked before anything is asked. A store with no time zone is told so and nothing is read (the server cannot work out its days).
 * The days live in this page's state and the area's memory only, tied to the store.
 */
export function DashboardPage() {
  const { store, storeZone, now, dashboardRange } = useCrmArea();
  const hasZone = store.timeZone.trim() !== "";
  const today = storeToday(now(), storeZone);
  const [applied, setApplied] = useState<DashboardRange>(() => arrivalRange(dashboardRange.read(), store.rooftopId));
  const [typed, setTyped] = useState<DashboardRange>(() => rangeShown(applied, today));
  const [problem, setProblem] = useState<RangeProblem | undefined>(undefined);
  const [forStore, setForStore] = useState(store.rooftopId);
  const fromRef = useRef<HTMLInputElement>(null);
  const toRef = useRef<HTMLInputElement>(null);

  // Another store: its own month to date (adjusted during render).
  if (!same(forStore, store.rooftopId)) {
    setForStore(store.rooftopId);
    setApplied(defaultDashboardRange);
    setTyped(rangeShown(defaultDashboardRange, today));
    setProblem(undefined);
  }

  // Kept in memory with the store, as it changes (never anywhere else).
  useEffect(() => {
    dashboardRange.keep({ storeId: store.rooftopId, filters: applied });
  }, [applied, dashboardRange, store.rooftopId]);

  const shown = rangeShown(applied, today);
  const query = useDashboard(hasZone ? shown : undefined);
  const days = words.dayRange(formatDay(shown.from), formatDay(shown.to));

  const apply = (range: DashboardRange) => {
    setProblem(undefined);
    setTyped(range);
    setApplied(rangeToKeep(range, today));
  };
  const onShow = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    const found = rangeProblem(typed, today);
    if (found !== undefined) {
      setProblem(found);
      (found.field === "from" ? fromRef : toRef).current?.focus();
      return;
    }
    apply(typed);
  };

  // m3 (Task 16 review): a store with no time zone shows no times, so no line says whose time zone they would be in.
  const header = (
    <CrmPageHeader
      title={words.title}
      showZoneLine={hasZone}
      actions={
        hasZone ? (
          <Button
            variant="secondary"
            busy={query.isFetching}
            onClick={() => {
              void query.refetch();
            }}
          >
            {words.refresh}
          </Button>
        ) : undefined
      }
    >
      <p className={styles.subline}>{hasZone ? words.storeAndDays(store.name, days) : store.name}</p>
    </CrmPageHeader>
  );

  if (!hasZone) {
    return (
      <div className={styles.page}>
        {header}
        <Banner tone="warn" title={words.noZone} />
      </div>
    );
  }

  const current = quickOf(shown, today);
  const error = query.error;
  const data = query.data;
  let body: ReactNode;
  if (data === undefined || query.isError) {
    if (!query.isError) body = <Spinner label={words.loading} showLabel />;
    else if (error instanceof ApiError && error.status === 503 && error.type === problemType("service-unavailable")) {
      body = <ErrorState title={words.busyTitle} detail={words.busyDetail} onRetry={() => void query.refetch()} />;
    } else {
      body = (
        <ErrorState
          title={words.failed}
          detail={error instanceof ApiError && error.status === 404 ? words.gone(store.name) : crmErrorMessage(error)}
          onRetry={() => void query.refetch()}
        />
      );
    }
  } else {
    body = <Figures figures={data.figures} storeName={store.name} />;
  }

  return (
    <div className={styles.page}>
      {header}
      <form aria-label={words.days} className={styles.days} onSubmit={onShow} noValidate>
        <div role="group" aria-label={words.quick} className={styles.quick}>
          {quickRanges.map((choice) => (
            <Button
              key={choice}
              variant="secondary"
              aria-pressed={current === choice}
              onClick={() => {
                apply(quickRange(choice, today));
              }}
            >
              {words.quickNames[choice]}
            </Button>
          ))}
        </div>
        <div className={styles.dayField}>
          <Field label={words.from} error={problem?.field === "from" ? problemWords[problem.problem] : undefined}>
            <DateInput
              ref={fromRef}
              value={typed.from}
              max={today}
              echo={formatDayLong(typed.from)}
              onChange={(event) => {
                const from = event.target.value;
                setTyped((range) => ({ ...range, from }));
              }}
            />
          </Field>
        </div>
        <div className={styles.dayField}>
          <Field label={words.to} error={problem?.field === "to" ? problemWords[problem.problem] : undefined}>
            <DateInput
              ref={toRef}
              value={typed.to}
              max={today}
              echo={formatDayLong(typed.to)}
              onChange={(event) => {
                const to = event.target.value;
                setTyped((range) => ({ ...range, to }));
              }}
            />
          </Field>
        </div>
        <div className={styles.showButton}>
          <Button variant="secondary" type="submit">
            {words.show}
          </Button>
        </div>
        <p className={styles.help}>{words.storeDays}</p>
      </form>
      {/*
        Always present, so each new answer is announced (Task 16 review m4: the days and the time of the read, emptied while a read runs,
        so a Refresh is heard even when nothing else changed). Before the first answer it is empty and out of the flow; once figures are
        on screen it keeps its height while it is empty, so a Refresh or a re-read does not move the figures (Task 17 review m4). Focus
        never moves.
      */}
      <p role="status" className={styles.status} data-testid="dashboard-status" data-holds-height={data !== undefined ? "" : undefined}>
        {data !== undefined && !query.isError && !query.isPlaceholderData && !query.isFetching
          ? `${words.showing(days)} ${words.asOf(formatStoreTime(data.readAt, storeZone))}`
          : ""}
      </p>
      {body}
    </div>
  );
}
