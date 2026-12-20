import { useId, type ReactNode } from "react";
import { Link } from "react-router";
import { paths } from "../../../app/paths";
import { ErrorState, Pill, Spinner, type Tone } from "../../../ui";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { crmErrorMessage } from "../crmProblems";
import { formatDay, formatStoreDateTime, formatStoreTime, storeDayRange, waitedFor } from "../crmTime";
import type { AppointmentItem, MyDayLead, MyDayReply, TaskItem } from "../crmTypes";
import { crmWords } from "../crmWords";
import { useMyDay } from "./useMyDay";
import styles from "./MyDayPage.module.css";

const words = crmWords.myDay;

/** New leads assigned to me and not answered, as the Leads list filters them (Task 14 reads these query names). */
const newLeadsListPath = `${paths.crm.leads}?status=New&assigned=me`;
/** My day's tasks (mine, open, due today or overdue) and appointments (mine, today): each page reads its preset once. */
const tasksListPath = `${paths.crm.tasks}?due=today`;
const appointmentsListPath = `${paths.crm.appointments}?with=me`;

const customerName = (name: string | null) => (name === null || name.trim() === "" ? words.customerWithNoName : name);

/** A link when the person can open the page, else the same words as plain text (never a link that is refused). */
function RowTarget({ to, children }: { to: string | undefined; children: string }) {
  return to === undefined ? <span className={styles.target}>{children}</span> : <Link to={to} className={styles.target}>{children}</Link>;
}

interface ListShape<T> {
  items: T[];
  total: number;
}

interface SectionProps<T> {
  title: string;
  /** The list; null shows `note` in its place. */
  list: ListShape<T> | null;
  empty: string;
  note?: string | undefined;
  /** Where "See all" goes when not every item is shown; left out, the count says the order instead. */
  seeAll?: string | undefined;
  row: (item: T) => ReactNode;
  rowKey: (item: T) => string;
}

/** One list of My day: its heading, its rows (at most 10), "10 of 12" with "See all" when there are more, or its empty line. */
function Section<T>({ title, list, empty, note, seeAll, row, rowKey }: SectionProps<T>) {
  const headingId = useId();
  return (
    <section aria-labelledby={headingId} className={styles.section}>
      <h2 id={headingId} className={styles.heading}>
        {title}
      </h2>
      {list === null ? (
        <p className={styles.note}>{note}</p>
      ) : list.items.length === 0 ? (
        <p className={styles.empty}>{empty}</p>
      ) : (
        <>
          <ul className={styles.rows}>
            {list.items.map((item) => (
              <li key={rowKey(item)} className={styles.row}>
                {row(item)}
              </li>
            ))}
          </ul>
          {list.total > list.items.length && (
            <p className={styles.more}>
              <span>
                {words.shownOf(list.items.length, list.total)}
                {seeAll === undefined && `, ${words.longestFirst}`}
              </span>
              {seeAll !== undefined && (
                // The name starts with the visible words (WCAG 2.5.3) and says which list.
                <Link to={seeAll} aria-label={words.seeAllOf(title)}>
                  {words.seeAll}
                </Link>
              )}
            </p>
          )}
        </>
      )}
    </section>
  );
}

const statusTone: Record<AppointmentItem["status"], Tone> = {
  Scheduled: "neutral",
  Confirmed: "good",
  Showed: "info",
  NoShow: "warn",
  Cancelled: "neutral",
};

/**
 * My day (design 5.2, screen 1): at the selected store, the person's new leads nobody has answered and the customers waiting for
 * their reply; their tasks due today or overdue (every store); their appointments today; and, with `lead.assign` there, the replies
 * nobody owns. Each row opens its lead or customer by id. Times are in the store's zone; "today" is the server's store day. A store
 * with no time zone still shows the other lists, and says why tasks and appointments are missing.
 */
export function MyDayPage() {
  const area = useCrmArea();
  const { store, storeZone, canAnywhere } = area;
  const query = useMyDay();
  const now = area.now();
  const customers = canAnywhere("customer.read");
  const customerPage = (id: string | null) => (customers && id !== null ? paths.crm.customer(id) : undefined);
  const day = query.data?.today ?? null;

  const header = (
    <CrmPageHeader title={words.title}>
      <p className={styles.subline}>{day === null ? store.name : words.storeAndDay(store.name, formatDay(day))}</p>
    </CrmPageHeader>
  );

  if (query.isPending) {
    return (
      <>
        {header}
        <Spinner label={words.loading} showLabel />
      </>
    );
  }
  if (query.isError) {
    return (
      <>
        {header}
        <ErrorState
          title={words.failed}
          detail={crmErrorMessage(query.error)}
          onRetry={() => {
            void query.refetch();
          }}
        />
      </>
    );
  }

  const data = query.data;
  const dayStart = day === null ? undefined : storeDayRange(day, storeZone).from;

  const leadRow = (lead: MyDayLead) => (
    <>
      <RowTarget to={paths.crm.lead(lead.leadId)}>{customerName(lead.customerDisplayName)}</RowTarget>
      <span className={styles.details}>
        {lead.leadSourceName}, {crmWords.leadType[lead.type]}
      </span>
      <span className={styles.when}>{waitedFor(lead.waitingSince, now)}</span>
    </>
  );
  const replyRow = (reply: MyDayReply) => (
    <>
      <RowTarget to={reply.leadId === null ? customerPage(reply.customerId) : paths.crm.lead(reply.leadId)}>
        {customerName(reply.customerDisplayName)}
      </RowTarget>
      <span className={styles.details}>{crmWords.channel[reply.channel]}</span>
      <span className={styles.when}>{waitedFor(reply.waitingSince, now)}</span>
    </>
  );
  const taskRow = (task: TaskItem) => {
    const due = task.dueAt;
    const overdue = due !== null && dayStart !== undefined && new Date(due).getTime() < new Date(dayStart).getTime();
    return (
      <>
        <RowTarget to={task.leadId !== null ? paths.crm.lead(task.leadId) : customerPage(task.customerId)}>{task.title}</RowTarget>
        {task.customerId !== null && <span className={styles.details}>{customerName(task.customerDisplayName)}</span>}
        {due !== null && (
          <span className={overdue ? styles.overdue : styles.when}>
            {overdue ? words.overdue(formatStoreDateTime(due, storeZone)) : words.due(formatStoreTime(due, storeZone))}
          </span>
        )}
        {task.priority === "High" && <Pill tone="warn">{words.highPriority}</Pill>}
      </>
    );
  };
  const appointmentRow = (appointment: AppointmentItem) => (
    <>
      <span className={styles.when}>
        {words.timeRange(formatStoreTime(appointment.scheduledStart, storeZone), formatStoreTime(appointment.scheduledEnd, storeZone))}
      </span>
      <RowTarget to={customerPage(appointment.customerId)}>{customerName(appointment.customerDisplayName)}</RowTarget>
      <span className={styles.details}>{crmWords.appointmentType[appointment.type]}</span>
      <Pill tone={statusTone[appointment.status]}>{crmWords.appointmentStatus[appointment.status]}</Pill>
    </>
  );

  return (
    <>
      {header}
      <div className={styles.sections}>
        <Section
          title={words.newLeads}
          list={data.newLeads}
          empty={words.noNewLeads}
          seeAll={newLeadsListPath}
          row={leadRow}
          rowKey={(lead) => lead.leadId}
        />
        <Section
          title={words.waiting}
          list={data.waiting}
          empty={words.noWaiting}
          row={replyRow}
          rowKey={(reply) => reply.customerId}
        />
        <Section
          title={words.tasks}
          list={data.tasks}
          empty={words.noTasks}
          note={words.noZone}
          seeAll={tasksListPath}
          row={taskRow}
          rowKey={(task) => task.id}
        />
        <Section
          title={words.appointments}
          list={data.appointments}
          empty={words.noAppointments}
          note={words.noZone}
          seeAll={appointmentsListPath}
          row={appointmentRow}
          rowKey={(appointment) => appointment.id}
        />
        {data.unowned !== null && (
          <Section
            title={words.unowned}
            list={data.unowned}
            empty={words.noUnowned}
            row={replyRow}
            rowKey={(reply) => reply.customerId}
          />
        )}
      </div>
    </>
  );
}
