import { useId, useRef, useState } from "react";
import { Button, ErrorState, Pager, Pill, Spinner, type Tone } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { crmErrorMessage } from "../crmProblems";
import { formatDayLong, formatStoreDate, formatStoreDateTime, formatStoreTime, storeDayAndTime, storeDayRange, storeToday, zoneName } from "../crmTime";
import type { AppointmentItem, TaskItem } from "../crmTypes";
import { crmWords } from "../crmWords";
import { AppointmentDialogHost, AppointmentStatusActions, BookAppointmentDialog, type AppointmentAsk, type HeldAppointmentDialog } from "./AppointmentDialogs";
import { AddTaskDialog, CancelTaskDialog, CompleteTaskDialog } from "./TaskDialogs";
import { pastPageSize, useCustomerAppointments, useLinkedTasks, usePastAppointments, workPageSize, type TaskLink } from "./workQueries";
import { canChangeTask, zoneOfStore } from "./workRules";
import { useWorkspace } from "./workspaceContext";
import { workspaceWords } from "./workspaceWords";
import styles from "./Work.module.css";

const taskWords = workspaceWords.tasks;
const appointmentWords = workspaceWords.appointments;

const statusTone: Record<AppointmentItem["status"], Tone> = { Scheduled: "neutral", Confirmed: "good", Showed: "info", NoShow: "warn", Cancelled: "neutral" };

/** The task the dialog is for, and the button that opened it (focus goes back to it while it is still on the page). */
type TaskDialog = { kind: "add" } | { kind: "complete" | "cancel"; task: TaskItem; index: number; opener: HTMLElement | null };

/**
 * The customer's tasks (design 5.3): open ones soonest due first, overdue marked as My day marks them, done ones on request. A lead page
 * lists its lead's tasks, a customer page the customer's; a salesperson sees their own (the server's rule) and is told so. Times are on
 * the workspace's clock (a task has no store). Add, Complete and Cancel follow the server's permission at the right store.
 */
function TasksSection() {
  const ws = useWorkspace();
  const { me, can, canAnywhere, now } = useCrmArea();
  const headingId = useId();
  const doneId = useId();
  const listId = useId();
  const link: TaskLink = ws.pageLeadId === undefined ? { customerId: ws.customer.id } : { leadId: ws.pageLeadId };
  const open = useLinkedTasks(link, true);
  const [showDone, setShowDone] = useState(false);
  const all = useLinkedTasks(link, false, showDone);
  const [dialog, setDialog] = useState<TaskDialog | undefined>(undefined);
  // The server shows other people's tasks only where the person holds lead.assign (m6): "all" only when that is every store where
  // they read leads; otherwise the own-tasks wording, which is never untrue.
  const leadStores = me.rooftops.filter((s) => s.permissions.includes("lead.read"));
  const seesAll = leadStores.length > 0 && leadStores.every((s) => s.permissions.includes("lead.assign"));
  const ctx = {
    userId: me.userId,
    can: (code: string, storeId: string) => can(code, storeId),
    canAnywhere,
    leads: ws.customer.leads,
    opportunities: ws.customer.opportunities,
  };
  const today = storeDayRange(storeToday(now(), ws.zone), ws.zone);

  const dueLine = (task: TaskItem) => {
    if (task.dueAt === null) return <p className={styles.muted}>{taskWords.noDue}</p>;
    const due = Date.parse(task.dueAt);
    if (due < Date.parse(today.from)) return <p className={styles.overdue}>{taskWords.overdue(formatStoreDateTime(task.dueAt, ws.zone))}</p>;
    if (due < Date.parse(today.to)) return <p className={styles.line}>{taskWords.dueToday(formatStoreTime(task.dueAt, ws.zone))}</p>;
    return <p className={styles.line}>{taskWords.due(formatStoreDateTime(task.dueAt, ws.zone))}</p>;
  };
  const whose = (task: TaskItem) =>
    task.assignedUserId === null ? null : (
      <p className={styles.muted}>
        {task.assignedUserId.toLowerCase() === me.userId.toLowerCase() ? taskWords.forYou : taskWords.forPerson(task.assignedUserDisplayName ?? appointmentWords.nameUnavailable)}
      </p>
    );

  /** After a task leaves the list: the next task's first action, else the section's heading; the opener while it is still there. */
  const focusAfterChange = (index: number, opener: HTMLElement | null) => () => {
    if (opener?.isConnected === true) return undefined;
    const list = document.getElementById(listId);
    const next = list?.children.item(index) ?? list?.lastElementChild ?? null;
    return next?.querySelector<HTMLElement>("button") ?? document.getElementById(headingId);
  };

  let body;
  if (open.data === undefined) {
    body = open.isError ? (
      <ErrorState title={taskWords.failed} detail={crmErrorMessage(open.error)} onRetry={() => void open.refetch()} headingLevel={3} />
    ) : (
      <Spinner label={taskWords.loading} showLabel />
    );
  } else if (open.data.items.length === 0) {
    body = <p className={styles.line}>{seesAll ? taskWords.emptyAll : taskWords.emptyOwn}</p>;
  } else {
    body = (
      <ul id={listId} aria-label={taskWords.openList} className={styles.list}>
        {open.data.items.map((task, index) => {
          const titleId = `${headingId}-${task.id}`;
          const changeable = canChangeTask(task, ctx);
          return (
            <li key={task.id} className={styles.row}>
              <div className={styles.rowTop}>
                <h3 id={titleId} className={styles.title} dir="auto">
                  {task.title}
                </h3>
                {task.priority === "High" && <Pill tone="warn">{taskWords.highPriority}</Pill>}
              </div>
              {dueLine(task)}
              <p className={styles.muted}>{taskWords.types[task.type]}</p>
              {whose(task)}
              {changeable && (
                <div className={styles.actions}>
                  <Button
                    variant="secondary"
                    aria-describedby={titleId}
                    onClick={(event) => {
                      setDialog({ kind: "complete", task, index, opener: event.currentTarget });
                    }}
                  >
                    {taskWords.complete}
                  </Button>
                  <Button
                    variant="secondary"
                    aria-describedby={titleId}
                    onClick={(event) => {
                      setDialog({ kind: "cancel", task, index, opener: event.currentTarget });
                    }}
                  >
                    {taskWords.cancelTask}
                  </Button>
                </div>
              )}
            </li>
          );
        })}
      </ul>
    );
  }

  const done = (all.data?.items ?? []).filter((task) => task.status !== "Open");
  return (
    <section aria-labelledby={headingId} className={styles.section}>
      <div className={styles.sectionTop}>
        <h2 id={headingId} tabIndex={-1} className={styles.heading}>
          {taskWords.heading}
        </h2>
        {can("lead.write", ws.actingStoreId) && (
          <Button
            variant="secondary"
            onClick={() => {
              setDialog({ kind: "add" });
            }}
          >
            {taskWords.add}
          </Button>
        )}
      </div>
      {!seesAll && <p className={styles.muted}>{taskWords.ownOnly}</p>}
      {body}
      <div>
        <Button
          variant="link"
          aria-expanded={showDone}
          aria-controls={doneId}
          onClick={() => {
            setShowDone((shown) => !shown);
          }}
        >
          {showDone ? taskWords.hideDone : taskWords.showDone}
        </Button>
      </div>
      <div id={doneId} hidden={!showDone} className={styles.section}>
        {showDone &&
          (all.data === undefined ? (
            all.isError ? (
              <ErrorState title={taskWords.failed} detail={crmErrorMessage(all.error)} onRetry={() => void all.refetch()} headingLevel={3} />
            ) : (
              <Spinner label={taskWords.loading} showLabel />
            )
          ) : done.length === 0 ? (
            <p className={styles.line}>{taskWords.noneDone}</p>
          ) : (
            <ul aria-label={taskWords.doneHeading} className={styles.list}>
              {done.map((task) => (
                <li key={task.id} className={styles.row}>
                  <div className={styles.rowTop}>
                    <h3 className={styles.title} dir="auto">
                      {task.title}
                    </h3>
                    <Pill tone={task.status === "Completed" ? "good" : "neutral"}>{taskWords.statuses[task.status]}</Pill>
                  </div>
                  {task.status === "Completed" && task.completedAt !== null && (
                    <p className={styles.line}>{taskWords.completedOn(formatStoreDateTime(task.completedAt, ws.zone))}</p>
                  )}
                  {whose(task)}
                </li>
              ))}
            </ul>
          ))}
      </div>
      {dialog?.kind === "add" && (
        <AddTaskDialog
          link={ws.pageLeadId === undefined ? { customerId: ws.customer.id } : { leadId: ws.pageLeadId }}
          storeId={ws.actingStoreId}
          zone={ws.zone}
          canAssign={can("lead.assign", ws.actingStoreId)}
          onClose={() => {
            setDialog(undefined);
          }}
        />
      )}
      {dialog?.kind === "complete" && (
        <CompleteTaskDialog
          task={dialog.task}
          onClose={() => {
            setDialog(undefined);
          }}
          returnFocusTo={focusAfterChange(dialog.index, dialog.opener)}
        />
      )}
      {dialog?.kind === "cancel" && (
        <CancelTaskDialog
          task={dialog.task}
          onClose={() => {
            setDialog(undefined);
          }}
          returnFocusTo={focusAfterChange(dialog.index, dialog.opener)}
        />
      )}
    </section>
  );
}

/**
 * One appointment: when (on its store's clock, the zone named when it is not the workspace's, the zone the page's times are read in),
 * type, status, with whom, store, reminder.
 */
function AppointmentRow({
  appointment,
  manyStores,
  headingId,
  onAsk,
}: {
  appointment: AppointmentItem;
  manyStores: boolean;
  headingId: string;
  onAsk: (ask: AppointmentAsk, zone: string, opener: HTMLElement) => void;
}) {
  const { me, stores, viewerZone } = useCrmArea();
  const ws = useWorkspace();
  const zone = zoneOfStore(me.rooftops, appointment.rooftopId, viewerZone);
  const zoneSuffix = zone === ws.zone ? "" : ` (${zoneName(zone)})`;
  const start = appointment.scheduledStart;
  const storeName = stores.find((s) => s.rooftopId.toLowerCase() === appointment.rooftopId.toLowerCase())?.name;
  return (
    <li className={styles.row}>
      <div className={styles.rowTop}>
        <h3 id={headingId} tabIndex={-1} className={styles.title}>
          {`${appointmentWords.when(formatStoreDate(start, zone), formatStoreTime(start, zone), formatStoreTime(appointment.scheduledEnd, zone))}${zoneSuffix}`}
        </h3>
        <Pill tone={statusTone[appointment.status]}>{crmWords.appointmentStatus[appointment.status]}</Pill>
      </div>
      <p className={styles.line}>{crmWords.appointmentType[appointment.type]}</p>
      <p className={styles.line}>
        {appointment.userId === null ? appointmentWords.withNobody : appointmentWords.withPerson(appointment.userDisplayName ?? appointmentWords.nameUnavailable)}
      </p>
      {manyStores && storeName !== undefined && <p className={styles.muted}>{appointmentWords.atStore(storeName)}</p>}
      {appointment.reminderSentAt !== null ? (
        <p className={styles.muted}>{appointmentWords.reminderSent}</p>
      ) : (
        appointment.reminderDueAt !== null && (
          <p className={styles.muted}>{`${appointmentWords.reminderPlanned(formatStoreDateTime(appointment.reminderDueAt, zone))}${zoneSuffix}`}</p>
        )
      )}
      {appointment.notes !== null && appointment.notes !== "" && (
        <p dir="auto" className={styles.body}>
          {appointment.notes}
        </p>
      )}
      <AppointmentStatusActions
        appointment={appointment}
        zone={zone}
        onAsk={(ask, opener) => {
          onAsk(ask, zone, opener);
        }}
        focusAfter={() => document.getElementById(headingId)}
      />
    </li>
  );
}

/**
 * The customer's appointments at the person's stores (design 5.3): today and later, then the past on request, newest first. An
 * appointment at a store the person cannot read is absent, and nothing says it exists. "Book appointment" books at the store acted for.
 */
function AppointmentsSection() {
  const ws = useWorkspace();
  const { can, now, stores } = useCrmArea();
  const headingId = useId();
  const pastId = useId();
  const from = storeDayRange(storeToday(now(), ws.zone), ws.zone).from;
  const upcoming = useCustomerAppointments(ws.customer.id, { from, page: 1, pageSize: workPageSize });
  const past = usePastAppointments(ws.customer.id, from);
  const [showPast, setShowPast] = useState(false);
  const [pastPage, setPastPage] = useState(1);
  const [booking, setBooking] = useState(false);
  // A row's dialog is held here, not in the row (Task 15 review I1): an appointment moved between "Today and later" and the past, or
  // off the first page, keeps its dialog and what was typed in it.
  const [held, setHeld] = useState<{ dialog: HeldAppointmentDialog; opener: HTMLElement } | undefined>(undefined);
  const headingRef = useRef<HTMLHeadingElement>(null);
  const rowsId = useId();
  const headingOf = (id: string) => `${rowsId}-${id.toLowerCase()}`;
  const manyStores = stores.length > 1;
  const onAsk = (appointment: AppointmentItem) => (ask: AppointmentAsk, zone: string, opener: HTMLElement) => {
    setHeld({ dialog: { ask, appointment, zone }, opener });
  };

  /** The list an appointment belongs in: today and later, or the past (as the two reads split them). */
  const listOf = (appointment: AppointmentItem) =>
    Date.parse(appointment.scheduledStart) >= Date.parse(from) ? appointmentWords.upcoming : appointmentWords.past;
  /**
   * Task 16 review I2: where a held dialog's appointment went, from the copy it has now against the one it opened with: its day in the
   * store's format and the list it is in, whenever either changed (also when it left both lists); nothing when neither did.
   */
  const elsewhere = (current: AppointmentItem, opened: AppointmentItem): string | undefined => {
    const zone = held?.dialog.zone ?? ws.zone;
    const dayNow = storeDayAndTime(current.scheduledStart, zone)?.day;
    if (dayNow === undefined) return undefined;
    if (dayNow === storeDayAndTime(opened.scheduledStart, zone)?.day && listOf(current) === listOf(opened)) return undefined;
    return appointmentWords.nowIn(formatDayLong(dayNow), listOf(current));
  };

  const pastItems = past.data?.items ?? [];
  const pastTotal = pastItems.length;
  const page = Math.min(pastPage, Math.max(1, Math.ceil(pastTotal / pastPageSize)));
  const pastShown = pastItems.slice((page - 1) * pastPageSize, page * pastPageSize);

  let body;
  if (upcoming.data === undefined || past.data === undefined) {
    const failed = upcoming.isError ? upcoming : past.isError ? past : undefined;
    body =
      failed === undefined ? (
        <Spinner label={appointmentWords.loading} showLabel />
      ) : (
        <ErrorState
          title={appointmentWords.failed}
          detail={crmErrorMessage(failed.error)}
          onRetry={() => {
            void upcoming.refetch();
            void past.refetch();
          }}
          headingLevel={3}
        />
      );
  } else if (upcoming.data.items.length === 0 && past.data.total === 0) {
    body = <p className={styles.line}>{appointmentWords.empty}</p>;
  } else {
    body = (
      <>
        {upcoming.data.items.length === 0 ? (
          <p className={styles.line}>{appointmentWords.noneUpcoming}</p>
        ) : (
          <ul aria-label={appointmentWords.upcoming} className={styles.list}>
            {upcoming.data.items.map((appointment) => (
              <AppointmentRow
                key={appointment.id}
                appointment={appointment}
                manyStores={manyStores}
                headingId={headingOf(appointment.id)}
                onAsk={onAsk(appointment)}
              />
            ))}
          </ul>
        )}
        {past.data.total > 0 && (
          <>
            <div>
              <Button
                variant="link"
                aria-expanded={showPast}
                aria-controls={pastId}
                onClick={() => {
                  setShowPast((shown) => !shown);
                }}
              >
                {showPast ? appointmentWords.hidePast : appointmentWords.showPast}
              </Button>
            </div>
            <div id={pastId} hidden={!showPast} className={styles.section}>
              {showPast && (
                <>
                  <ul aria-label={appointmentWords.past} className={styles.list}>
                    {pastShown.map((appointment) => (
                      <AppointmentRow
                        key={appointment.id}
                        appointment={appointment}
                        manyStores={manyStores}
                        headingId={headingOf(appointment.id)}
                        onAsk={onAsk(appointment)}
                      />
                    ))}
                  </ul>
                  <Pager page={page} pageSize={pastPageSize} total={pastTotal} onPage={setPastPage} label={appointmentWords.pastPages} />
                </>
              )}
            </div>
          </>
        )}
      </>
    );
  }

  return (
    <section aria-labelledby={headingId} className={styles.section}>
      <div className={styles.sectionTop}>
        <h2 id={headingId} ref={headingRef} tabIndex={-1} className={styles.heading}>
          {appointmentWords.heading}
        </h2>
        {can("appointment.write", ws.actingStoreId) && (
          <Button
            variant="secondary"
            onClick={() => {
              setBooking(true);
            }}
          >
            {appointmentWords.book}
          </Button>
        )}
      </div>
      {body}
      {held !== undefined && (
        <AppointmentDialogHost
          held={held.dialog}
          listed={[...(upcoming.data?.items ?? []), ...pastItems].find((a) => a.id.toLowerCase() === held.dialog.appointment.id.toLowerCase())}
          elsewhere={elsewhere}
          onClose={() => {
            setHeld(undefined);
          }}
          returnFocusTo={() => {
            if (held.opener.isConnected) return undefined;
            return document.getElementById(headingOf(held.dialog.appointment.id)) ?? headingRef.current;
          }}
        />
      )}
      {booking && (
        <BookAppointmentDialog
          storeId={ws.actingStoreId}
          customerId={ws.customer.id}
          zone={ws.zone}
          onClose={() => {
            setBooking(false);
          }}
        />
      )}
    </section>
  );
}

/** The Tasks and appointments tab of the customer workspace (design 5.3). */
export function WorkPanel() {
  return (
    <div className={styles.panel}>
      <TasksSection />
      <AppointmentsSection />
    </div>
  );
}
