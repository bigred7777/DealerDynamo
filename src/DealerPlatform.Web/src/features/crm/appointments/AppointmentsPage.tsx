import { useEffect, useId, useRef, useState } from "react";
import { Link, useLocation, useNavigate } from "react-router";
import { ApiError } from "../../../api/problem";
import { paths } from "../../../app/paths";
import { useAuth } from "../../../app/useAuth";
import { Button, DateInput, ErrorState, Field, Pager, Pill, Spinner, type Tone } from "../../../ui";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { crmErrorMessage } from "../crmProblems";
import { formatDay, formatDayLong, formatStoreDateTime, formatStoreTime, storeDayAndTime, storeToday } from "../crmTime";
import type { AppointmentItem } from "../crmTypes";
import { crmWords } from "../crmWords";
import { ChooseCustomerDialog } from "../customers/ChooseCustomerDialog";
import {
  AppointmentDialogHost,
  AppointmentStatusActions,
  BookAppointmentDialog,
  type AppointmentAsk,
  type HeldAppointmentDialog,
} from "../workspace/AppointmentDialogs";
import { zoneOfStore } from "../workspace/workRules";
import { workspaceWords } from "../workspace/workspaceWords";
import {
  appointmentListQuery,
  arrivalAppointmentFilters,
  presetFrom,
  shiftDay,
  whoseShown,
  type AppointmentFilters,
} from "./appointmentListParams";
import { useAppointmentList } from "./appointmentQueries";
import { appointmentWords as words } from "./appointmentWords";
import styles from "./Appointments.module.css";

const rowWords = workspaceWords.appointments;
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();
const statusTone: Record<AppointmentItem["status"], Tone> = { Scheduled: "neutral", Confirmed: "good", Showed: "info", NoShow: "warn", Cancelled: "neutral" };
const wholeDay = /^\d{4}-\d{2}-\d{2}$/;

/**
 * The dialog open on the page. A row's dialog is held here, not in the row (Task 15 review I1): when the appointment leaves the day's
 * list (moved to another day, or given to someone else while Mine is shown) the dialog stays open with what was typed and says where it
 * went; the row's place and the button that opened it decide where focus goes after.
 */
type PageDialog =
  | { kind: "pick" }
  | { kind: "book"; customer: { id: string; name: string } }
  | { kind: "row"; held: HeldAppointmentDialog; index: number; opener: HTMLElement };

interface AppointmentRowProps {
  appointment: AppointmentItem;
  linkCustomer: boolean;
  headingId: string;
  onAsk: (ask: AppointmentAsk, zone: string, opener: HTMLElement) => void;
}

/** One appointment: its time on the store's clock, the customer, type, with whom, status, reminder and notes, and its actions. */
function AppointmentRow({ appointment, linkCustomer, headingId, onAsk }: AppointmentRowProps) {
  const { me, viewerZone } = useCrmArea();
  const zone = zoneOfStore(me.rooftops, appointment.rooftopId, viewerZone);
  const name = appointment.customerDisplayName === null || appointment.customerDisplayName.trim() === "" ? crmWords.myDay.customerWithNoName : appointment.customerDisplayName;
  return (
    <li className={appointment.status === "Cancelled" ? styles.cancelledRow : styles.row} data-appointment-row="">
      <div className={styles.rowTop}>
        <h3 id={headingId} tabIndex={-1} className={styles.title}>
          {crmWords.myDay.timeRange(formatStoreTime(appointment.scheduledStart, zone), formatStoreTime(appointment.scheduledEnd, zone))}
        </h3>
        <Pill tone={statusTone[appointment.status]}>{crmWords.appointmentStatus[appointment.status]}</Pill>
      </div>
      <p className={styles.facts}>
        <span className={styles.wrap}>{linkCustomer ? <Link to={paths.crm.customer(appointment.customerId)}>{name}</Link> : name}</span>
        <span>{crmWords.appointmentType[appointment.type]}</span>
        <span>{appointment.userId === null ? rowWords.withNobody : rowWords.withPerson(appointment.userDisplayName ?? rowWords.nameUnavailable)}</span>
      </p>
      {appointment.reminderSentAt !== null ? (
        <p className={styles.muted}>{rowWords.reminderSent}</p>
      ) : (
        appointment.reminderDueAt !== null && <p className={styles.muted}>{rowWords.reminderPlanned(formatStoreDateTime(appointment.reminderDueAt, zone))}</p>
      )}
      {appointment.notes !== null && appointment.notes !== "" && (
        <p dir="auto" className={styles.notes}>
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
 * The Appointments page (design 5.2 screen 9, `/crm/appointments`, `lead.read` at the selected store): the selected store's
 * appointments for one store day (today on the store's clock at first; Previous day, Next day, Today, or a day typed), in start
 * order, mine or everyone's (the server shows everyone's to anyone who reads leads there; everyone's is the default for a person who
 * assigns leads at the store, their own for others). Times are on the store's clock. The status actions and Book need
 * `appointment.write` at the store; Book finds the customer first (it needs `customer.read`). The day, the choice and the page live in
 * this page's state and the area's memory only; My day's "See all" brings `with=me` once.
 */
export function AppointmentsPage() {
  const { me, store, storeZone, can, canAnywhere, now, appointmentFilters } = useCrmArea();
  const location = useLocation();
  const navigate = useNavigate();
  const auth = useAuth();
  const radioName = useId();
  const whoseId = useId();
  const rowsId = useId();
  const bookRef = useRef<HTMLButtonElement>(null);
  const dayHeadingId = useId();
  const [applied, setApplied] = useState<AppointmentFilters>(() => presetFrom(location.search) ?? arrivalAppointmentFilters(appointmentFilters.read(), store.rooftopId));
  const [forStore, setForStore] = useState(store.rooftopId);
  const [dialog, setDialog] = useState<PageDialog | undefined>(undefined);

  // Another store: its own list from page 1, the same day and choice (adjusted during render).
  if (!same(forStore, store.rooftopId)) {
    setForStore(store.rooftopId);
    setApplied((current) => ({ ...current, page: 1 }));
  }

  // Kept in memory as they change, with the store they are for (never anywhere else).
  useEffect(() => {
    appointmentFilters.keep({ storeId: store.rooftopId, filters: applied });
  }, [applied, appointmentFilters, store.rooftopId]);

  // My day's link (or any address with values) is taken out of the address once read.
  useEffect(() => {
    if (location.search !== "") void navigate(paths.crm.appointments, { replace: true });
  }, [location.search, navigate]);

  const today = storeToday(now(), storeZone);
  const day = applied.day === "" ? today : applied.day;
  const whose = whoseShown(applied, can("lead.assign"));
  const list = useAppointmentList(appointmentListQuery(store.rooftopId, day, whose, me.userId, applied.page, storeZone));

  // The day field holds what is typed; the list reads a whole day only (a native date field gives "" until the date is whole).
  const [dayTyped, setDayTyped] = useState(day);
  const [typedFor, setTypedFor] = useState(day);
  if (typedFor !== day) {
    setTypedFor(day);
    setDayTyped(day);
  }

  // A 404 means the person lost lead.read at the store a moment ago: read who they are again, once per store.
  const gone = list.error instanceof ApiError && list.error.status === 404;
  const recheckedFor = useRef<string | undefined>(undefined);
  useEffect(() => {
    if (!gone || recheckedFor.current === store.rooftopId) return;
    recheckedFor.current = store.rooftopId;
    void auth.refresh();
  }, [gone, auth, store.rooftopId]);

  const showDay = (next: string) => {
    setApplied((current) => ({ ...current, day: next === today ? "" : next, page: 1 }));
  };
  const setWhose = (next: "me" | "everyone") => {
    setApplied((current) => ({ ...current, whose: next, page: 1 }));
  };

  const data = list.data;
  const shownDay = formatDay(day);
  const headingOf = (id: string) => `${rowsId}-${id.toLowerCase()}`;

  // I2: a page past the end (its last appointments left the list) moves back to the last page that has any (adjusted during render).
  if (data !== undefined && data.items.length === 0 && data.total > 0 && applied.page > 1) {
    const last = Math.max(1, Math.ceil(data.total / data.pageSize));
    if (last !== applied.page) setApplied((current) => ({ ...current, page: last }));
  }

  /** After a row's dialog closes: the opener while it is still there, else the row's heading, else the next row's, else the day's. */
  const focusAfterRow = (id: string, index: number, opener: HTMLElement) => () => {
    if (opener.isConnected) return undefined;
    const own = document.getElementById(headingOf(id));
    if (own !== null) return own;
    const rows = [...(document.getElementById(rowsId)?.querySelectorAll<HTMLElement>("[data-appointment-row] h3") ?? [])];
    return rows[index] ?? document.getElementById(dayHeadingId);
  };

  /** Where an appointment the day's list no longer shows has gone, as the dialog knows it now (nothing while the list shows it). */
  const elsewhere = (current: AppointmentItem, _opened: AppointmentItem, listed: boolean): string | undefined => {
    if (listed) return undefined;
    const zone = zoneOfStore(me.rooftops, current.rooftopId, storeZone);
    const onDay = storeDayAndTime(current.scheduledStart, zone)?.day;
    if (onDay !== undefined && onDay !== day) return rowWords.nowOn(formatDayLong(onDay));
    if (whose === "me" && !(current.userId !== null && same(current.userId, me.userId))) {
      return current.userId === null ? rowWords.nowWithNobody : rowWords.nowWith(current.userDisplayName ?? rowWords.nameUnavailable);
    }
    return rowWords.notListed;
  };
  let body;
  if (data === undefined) {
    body = list.isError ? (
      <ErrorState title={words.failed} detail={gone ? words.gone(store.name) : crmErrorMessage(list.error)} onRetry={() => void list.refetch()} />
    ) : (
      <Spinner label={words.loading} showLabel />
    );
  } else if (data.total === 0) {
    body = <p className={styles.note}>{whose === "me" ? words.noneMine(shownDay) : words.none(shownDay)}</p>;
  } else {
    body = (
      <>
        <p className={styles.note}>{words.order}</p>
        {data.items.some((a) => a.status === "Cancelled") && <p className={styles.note}>{words.cancelledListed}</p>}
        <ul id={rowsId} aria-label={words.listOn(shownDay)} className={styles.list}>
          {data.items.map((appointment, index) => (
            <AppointmentRow
              key={appointment.id}
              appointment={appointment}
              linkCustomer={canAnywhere("customer.read")}
              headingId={headingOf(appointment.id)}
              onAsk={(ask, zone, opener) => {
                setDialog({ kind: "row", held: { ask, appointment, zone }, index, opener });
              }}
            />
          ))}
        </ul>
        {data.total > data.pageSize && (
          <Pager
            page={data.page}
            pageSize={data.pageSize}
            total={data.total}
            busy={list.isFetching && list.isPlaceholderData}
            label={words.pages}
            onPage={(page) => {
              setApplied((current) => ({ ...current, page }));
            }}
          />
        )}
      </>
    );
  }

  const status = data === undefined || data.total === 0 ? "" : words.count(data.total);
  const canBook = can("appointment.write") && canAnywhere("customer.read");

  return (
    <div className={styles.page}>
      <CrmPageHeader
        title={words.title}
        actions={
          canBook ? (
            <Button
              ref={bookRef}
              variant="primary"
              onClick={() => {
                setDialog({ kind: "pick" });
              }}
            >
              {words.book}
            </Button>
          ) : undefined
        }
      >
        {!can("appointment.write") && <p className={styles.subline}>{words.readOnly}</p>}
      </CrmPageHeader>
      <div className={styles.controls}>
        <div role="group" aria-label={words.dayGroup} className={styles.dayControls}>
          <Button
            variant="secondary"
            onClick={() => {
              showDay(shiftDay(day, -1));
            }}
          >
            {words.previousDay}
          </Button>
          <div className={styles.dayField}>
            <Field label={words.day}>
              <DateInput
                value={dayTyped}
                onChange={(event) => {
                  const value = event.target.value;
                  setDayTyped(value);
                  if (wholeDay.test(value)) showDay(value);
                }}
              />
            </Field>
          </div>
          <Button
            variant="secondary"
            onClick={() => {
              showDay(shiftDay(day, 1));
            }}
          >
            {words.nextDay}
          </Button>
          <Button
            variant="link"
            onClick={() => {
              showDay(today);
            }}
          >
            {words.today}
          </Button>
        </div>
        <div role="radiogroup" aria-labelledby={whoseId} className={styles.whose}>
          <span id={whoseId} className={styles.whoseLabel}>
            {words.whose}
          </span>
          {(["everyone", "me"] as const).map((choice) => (
            <label key={choice} className={styles.radio}>
              <input
                type="radio"
                name={radioName}
                value={choice}
                checked={whose === choice}
                onChange={() => {
                  setWhose(choice);
                }}
              />
              {choice === "me" ? words.mine : words.everyone}
            </label>
          ))}
        </div>
      </div>
      <h2 id={dayHeadingId} tabIndex={-1} className={styles.dayHeading}>
        {formatDayLong(day)}
      </h2>
      {/* Always present, so a new list's outcome is announced; empty (and out of the flow) while it loads. */}
      <p role="status" className={styles.status} data-testid="appointments-status">
        {status}
      </p>
      {body}
      {dialog?.kind === "pick" && (
        <ChooseCustomerDialog
          title={words.pickTitle}
          onPick={(customer) => {
            setDialog({ kind: "book", customer });
          }}
          onClose={() => {
            setDialog(undefined);
          }}
        />
      )}
      {dialog?.kind === "row" && (
        <AppointmentDialogHost
          held={dialog.held}
          listed={data?.items.find((a) => same(a.id, dialog.held.appointment.id))}
          elsewhere={elsewhere}
          onClose={() => {
            setDialog(undefined);
          }}
          returnFocusTo={focusAfterRow(dialog.held.appointment.id, dialog.index, dialog.opener)}
        />
      )}
      {dialog?.kind === "book" && (
        <BookAppointmentDialog
          storeId={store.rooftopId}
          customerId={dialog.customer.id}
          zone={storeZone}
          forCustomer={dialog.customer.name}
          returnFocusTo={() => bookRef.current}
          onClose={() => {
            setDialog(undefined);
          }}
        />
      )}
    </div>
  );
}
