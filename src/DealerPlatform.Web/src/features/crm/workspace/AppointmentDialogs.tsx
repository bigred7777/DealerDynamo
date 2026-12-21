import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useLayoutEffect, useRef, useState, type SubmitEvent } from "react";
import { ApiError, isStaleWrite } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Checkbox, DateInput, Dialog, Field, PersonPicker, Select, TextArea, TimeInput, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { crmKeys } from "../crmKeys";
import { pickerPeople, useAssignablePeople } from "../crmPeople";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import { crmWords } from "../crmWords";
import { formatDayLong, formatStoreTime, formatTimeOfDay, storeDayAndTime, storeToday, zoneName } from "../crmTime";
import type { AppointmentItem } from "../crmTypes";
import { useBookAppointment, useChangeAppointmentStatus, useMoveAppointment, type AppointmentType, type ChangeAppointmentStatus } from "./appointmentWrites";
import { checkAppointment, type AppointmentField } from "./workForms";
import { isConflict, readAppointment } from "./workQueries";
import { appointmentLengths, timelyChanges } from "./workRules";
import { workspaceWords } from "./workspaceWords";
import styles from "./Work.module.css";

const words = workspaceWords.appointments;
const same = (a: string | null | undefined, b: string | null | undefined) => a != null && b != null && a.toLowerCase() === b.toLowerCase();
const live = (status: AppointmentItem["status"]) => status === "Scheduled" || status === "Confirmed";

interface Refusal {
  title: string;
  line?: string | undefined;
  stale?: boolean | undefined;
  /** The appointment can no longer be changed: only Close is left. */
  final?: boolean | undefined;
  /** 409 overlap: the person's name; "Book it anyway" for `lead.assign`. */
  overlap?: boolean | undefined;
}

export interface BookAppointmentDialogProps {
  /** Where it is booked (the store acted for), or, to reschedule, the appointment's own store. */
  storeId: string;
  customerId: string;
  /** The store's zone: the day and start are on its clock. */
  zone: string;
  /** The appointment to reschedule; undefined to book a new one. */
  appointment?: AppointmentItem | undefined;
  /** The customer's name, said as "For {name}" where nothing else on screen says whom it is for (Task 15's Appointments page). */
  forCustomer?: string | undefined;
  /**
   * Where the appointment went (Task 15 review I1, Task 16 review I2): given the appointment as the dialog knows it now (after a Reload,
   * as it is saved) and as it was opened, the line to say, or undefined when there is nothing to say. The dialog stays open and says so.
   */
  elsewhere?: Elsewhere | undefined;
  onClose: () => void;
  returnFocusTo?: (() => HTMLElement | null | undefined) | undefined;
}

/** Where an appointment went: `current` as the dialog knows it now, `opened` as it was when the dialog opened. */
export type Elsewhere = (current: AppointmentItem, opened: AppointmentItem) => string | undefined;

const types: readonly AppointmentType[] = ["Sales", "Service", "Delivery"];

interface FormValues {
  type: AppointmentType;
  day: string;
  time: string;
  /** Minutes. */
  length: number;
  /** undefined: a new booking, with the person themselves when they can be given work; "" nobody. */
  userId: string | undefined;
  notes: string;
}

/** The row's start on the store's clock, and the instant itself (an untouched day and time send it back as it was). */
function originalOf(row: AppointmentItem | undefined, zone: string): { day: string; time: string; start: string } | undefined {
  if (row === undefined) return undefined;
  const at = storeDayAndTime(row.scheduledStart, zone);
  return at === undefined ? undefined : { ...at, start: row.scheduledStart };
}

/** The form as the row fills it (a new booking: today, no time, an hour, notes empty). */
function formValuesOf(row: AppointmentItem | undefined, original: { day: string; time: string } | undefined, today: string): FormValues {
  return {
    type: row?.type ?? "Sales",
    day: original?.day ?? today,
    time: original?.time ?? "",
    length: row === undefined ? 60 : Math.max(1, Math.round((Date.parse(row.scheduledEnd) - Date.parse(row.scheduledStart)) / 60_000)),
    userId: row === undefined ? undefined : (row.userId ?? ""),
    notes: row?.notes ?? "",
  };
}

/**
 * Books an appointment at a store, or reschedules one (design 5.3). Type (new ones only: the server keeps an appointment's type), the
 * day and start on the store's clock (a time that has passed is refused when it was chosen here), the length, with whom (the people
 * who can be given work at the store; no "No one yet" once someone is set, as the server cannot take a person off) and notes. Before
 * saving it says what the server will do: a reminder to the customer by text or email if they agreed (and there is time for one), and
 * for a sales booking the opportunity's stage. A move sends only what changed, and the original start when the day and time are as
 * they were. An overlap names the person; a manager may book it anyway. A change someone else made first is said, with Reload.
 */
export function BookAppointmentDialog({ storeId, customerId, zone, appointment: opened, forCustomer, elsewhere, onClose, returnFocusTo }: BookAppointmentDialogProps) {
  const { me, can, now, viewerZone } = useCrmArea();
  const book = useBookAppointment();
  const move = useMoveAppointment();
  const write = opened === undefined ? book : move;
  const queryClient = useQueryClient();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const formId = useId();
  const people = useAssignablePeople(storeId, can("lead.read", storeId));
  const canOverride = can("lead.assign", storeId);
  const storeName = me.rooftops.find((s) => same(s.rooftopId, storeId))?.name ?? "";
  const [appointment, setAppointment] = useState(opened);
  // The row the form was filled from: what was opened, then what a Reload read (C1: a field the person never touched follows it).
  const [original, setOriginal] = useState(() => originalOf(opened, zone));
  const [baseline, setBaseline] = useState(() => formValuesOf(opened, original, storeToday(now(), zone)));
  const [values, setValues] = useState(baseline);
  // What the form holds now, for the Reload merge after its read (Task 14 review m3: typing while the read runs is not lost).
  const valuesRef = useRef(values);
  useEffect(() => {
    valuesRef.current = values;
  }, [values]);
  const [errors, setErrors] = useState<Partial<Record<AppointmentField | "userId", string>>>({});
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);
  const [allowOverlap, setAllowOverlap] = useState(false);
  const [reloading, setReloading] = useState(false);
  // After a Reload: the start someone else saved, when the person had typed their own (theirs is what Save sends).
  const [savedStart, setSavedStart] = useState<string | undefined>(undefined);
  // After a Reload: the fields both people changed (the person's own value stays; a line says someone else changed it).
  const [changedToo, setChangedToo] = useState<{ notes: boolean; person: string | undefined }>({ notes: false, person: undefined });
  const dayRef = useRef<HTMLInputElement>(null);
  const timeRef = useRef<HTMLInputElement>(null);
  const notesRef = useRef<HTMLTextAreaElement>(null);
  const userIdRef = useRef<HTMLSelectElement>(null);
  const set = <K extends keyof FormValues>(key: K, value: FormValues[K]) => {
    setValues((current) => ({ ...current, [key]: value }));
  };

  // A new booking is with the person themselves when they can be given work here; nobody until the list says so.
  const listed = people.data ?? [];
  const userId = values.userId ?? (listed.some((p) => same(p.userId, me.userId)) ? me.userId : "");
  const personName = (id: string) =>
    listed.find((p) => same(p.userId, id))?.displayName ?? (same(id, appointment?.userId) ? (appointment?.userDisplayName ?? undefined) : undefined);
  const moved = original !== undefined && (values.day !== original.day || values.time !== original.time);
  const lengths: number[] = [...new Set([...appointmentLengths, baseline.length, values.length])].sort((a, b) => a - b);

  const reload = () =>
    runOnce(async () => {
      if (appointment === undefined) return;
      setReloading(true);
      try {
        void queryClient.invalidateQueries({ queryKey: crmKeys.appointmentLists() });
        const fresh = await readAppointment(appointment.id);
        if (fresh === undefined || !live(fresh.status)) {
          setRefusal({ title: words.cannotChange, final: true });
          return;
        }
        // C1: the fresh row becomes the baseline. A field the person never changed takes what is saved now (someone else's move,
        // person or notes is kept, never reverted); only what they changed themselves stays as typed.
        const freshOriginal = originalOf(fresh, zone);
        const freshValues = formValuesOf(fresh, freshOriginal, baseline.day);
        const typed = valuesRef.current;
        const next = { ...freshValues };
        for (const key of Object.keys(typed) as (keyof FormValues)[]) {
          if (typed[key] !== baseline[key]) Object.assign(next, { [key]: typed[key] });
        }
        // Task 13 review I1: the start (day and time) is ONE field. If the person changed it and someone else moved it too, neither
        // typed part is kept: both take the colleague's start, and the person chooses again if they still want to move it.
        const typedStart = typed.day !== baseline.day || typed.time !== baseline.time;
        const startMoved = freshValues.day !== baseline.day || freshValues.time !== baseline.time;
        if (typedStart && startMoved) {
          next.day = freshValues.day;
          next.time = freshValues.time;
        }
        setValues(next);
        setSavedStart(typedStart && startMoved ? `${formatDayLong(freshValues.day)}, ${formatTimeOfDay(freshValues.time)}` : undefined);
        // m1: a field both people changed keeps the person's own value, and a line under it says the colleague's (never the notes' text).
        const both = (key: "notes" | "userId") =>
          typed[key] !== baseline[key] && freshValues[key] !== baseline[key] && typed[key] !== freshValues[key];
        setChangedToo({
          notes: both("notes"),
          person: both("userId") && fresh.userId != null ? (personName(fresh.userId) ?? fresh.userDisplayName ?? words.nameUnavailable) : undefined,
        });
        setBaseline(freshValues);
        setOriginal(freshOriginal);
        setAppointment(fresh);
        setRefusal(undefined);
      } catch (error) {
        setRefusal({ title: words.notSaved, line: crmErrorMessage(error), stale: true });
      } finally {
        setReloading(false);
      }
    });

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    void runOnce(async () => {
      const checked = checkAppointment(values, now(), zone, original);
      if (!checked.ok) {
        setErrors(checked.errors);
        const first = (["day", "time", "notes"] as const).find((field) => checked.errors[field] !== undefined);
        if (first !== undefined) ({ day: dayRef, time: timeRef, notes: notesRef })[first].current?.focus();
        return;
      }
      setErrors({});
      const overlapAllowed = refusal?.overlap === true && allowOverlap;
      setRefusal(undefined);
      const { start, end, notes } = checked.value;
      try {
        if (appointment === undefined) {
          await book.mutateAsync({
            storeId,
            customerId,
            type: values.type,
            scheduledStart: start,
            scheduledEnd: end,
            userId: userId === "" ? undefined : userId,
            notes: notes === "" ? undefined : notes,
            allowOverlap: overlapAllowed,
          });
          book.reset();
          toast.show(words.booked);
        } else {
          const changes: { scheduledStart?: string; scheduledEnd?: string; userId?: string; notes?: string } = {};
          if (Date.parse(start) !== Date.parse(appointment.scheduledStart)) changes.scheduledStart = start;
          if (Date.parse(end) !== Date.parse(appointment.scheduledEnd)) changes.scheduledEnd = end;
          if (userId !== "" && !same(userId, appointment.userId)) changes.userId = userId;
          if (notes !== (appointment.notes ?? "")) changes.notes = notes;
          if (Object.keys(changes).length === 0) {
            onClose();
            return;
          }
          await move.mutateAsync({ appointment, changes, allowOverlap: overlapAllowed });
          move.reset();
          toast.show(words.moved);
        }
        onClose();
      } catch (error) {
        write.reset();
        if (isSessionEnded(error)) return;
        setAllowOverlap(false);
        if (isConflict(error, "overlap")) {
          const name = userId === "" ? undefined : personName(userId);
          setRefusal({ title: name === undefined ? words.overlapSomeone : words.overlap(name), line: canOverride ? undefined : words.overlapNext, overlap: true });
          return;
        }
        if (isStaleWrite(error) || (error instanceof ApiError && error.status === 428)) {
          // 412: changed by someone else; 428: sent without a version (the app's own words). Either way: Reload, then again.
          setRefusal({ title: error instanceof ApiError && error.status === 428 ? error.message : words.stale, line: words.staleNext, stale: true });
          return;
        }
        if (isConflict(error, "invalid-status")) {
          void queryClient.invalidateQueries({ queryKey: crmKeys.appointmentLists() });
          setRefusal({ title: words.cannotChange, final: true });
          return;
        }
        if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined) {
          const found: Partial<Record<AppointmentField | "userId", string>> = {};
          if ("userId" in error.fieldErrors) {
            const name = userId === "" ? undefined : personName(userId);
            found.userId = name === undefined ? words.someoneGone : words.personGone(name);
            void queryClient.invalidateQueries({ queryKey: crmKeys.people(storeId) });
          }
          if ("notes" in error.fieldErrors) found.notes = words.notesTooLong;
          if ("scheduledEnd" in error.fieldErrors || "scheduledStart" in error.fieldErrors) found.time = words.wholeTime;
          if (Object.keys(found).length > 0) {
            setErrors(found);
            // The first field in error, in the form's order (m5).
            if (found.time !== undefined) timeRef.current?.focus();
            else if (found.userId !== undefined) userIdRef.current?.focus();
            else notesRef.current?.focus();
            return;
          }
        }
        if (isUnclearOutcome(error)) {
          void queryClient.invalidateQueries({ queryKey: crmKeys.appointmentLists() });
          setRefusal({ title: words.unclear.title, line: words.unclear.next });
          return;
        }
        if (mayBeAccessChange(error)) void auth.refresh();
        setRefusal({ title: words.notSaved, line: crmErrorMessage(error) });
      }
    });
  };

  const echoTime = values.time === "" ? "" : zone === viewerZone ? formatTimeOfDay(values.time) : workspaceWords.tasks.zoneEcho(formatTimeOfDay(values.time), zoneName(zone));
  const busy = write.isPending || reloading;
  const final = refusal?.final === true;
  const current = appointment?.userId == null ? undefined : { id: appointment.userId, name: appointment.userDisplayName ?? words.nameUnavailable };
  const whereNow = appointment === undefined || opened === undefined ? undefined : elsewhere?.(appointment, opened);

  return (
    <Dialog
      title={appointment === undefined ? words.bookTitle : words.rescheduleTitle}
      description={words.at(storeName, zoneName(zone))}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        final ? null : (
          <>
            <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
              {workspaceWords.log.cancel}
            </Button>
            <Button variant="primary" type="submit" form={formId} busy={write.isPending}>
              {appointment === undefined ? words.save : words.saveMove}
            </Button>
          </>
        )
      }
    >
      <form id={formId} className={styles.form} noValidate onSubmit={submit}>
        {forCustomer !== undefined && <p className={styles.line}>{workspaceWords.forCustomer(forCustomer)}</p>}
        <p role="status" className={styles.whereNow}>
          {whereNow}
        </p>
        {refusal !== undefined && (
          <Banner
            tone={final ? "warn" : "bad"}
            title={refusal.title}
            action={refusal.stale === true ? { label: words.reload, onClick: () => void reload() } : undefined}
          >
            {refusal.line !== undefined && <p>{refusal.line}</p>}
          </Banner>
        )}
        {refusal?.overlap === true && canOverride && (
          <Checkbox
            label={words.overlapAnyway}
            checked={allowOverlap}
            onChange={(event) => {
              setAllowOverlap(event.target.checked);
            }}
          />
        )}
        {!final && (
          <>
            {appointment === undefined && (
              <Field label={words.type}>
                <Select
                  value={values.type}
                  onChange={(event) => {
                    set("type", event.target.value as AppointmentType);
                  }}
                >
                  {types.map((type) => (
                    <option key={type} value={type}>
                      {crmWords.appointmentType[type]}
                    </option>
                  ))}
                </Select>
              </Field>
            )}
            <div className={styles.pair}>
              <Field label={words.day} error={errors.day} required>
                <DateInput
                  ref={dayRef}
                  value={values.day}
                  echo={formatDayLong(values.day)}
                  onChange={(event) => {
                    set("day", event.target.value);
                  }}
                />
              </Field>
              <Field label={words.start} error={errors.time} required>
                <TimeInput
                  ref={timeRef}
                  value={values.time}
                  echo={echoTime}
                  onChange={(event) => {
                    set("time", event.target.value);
                  }}
                />
              </Field>
            </div>
            <Field label={words.length}>
              <Select
                value={String(values.length)}
                onChange={(event) => {
                  set("length", Number(event.target.value));
                }}
              >
                {lengths.map((minutes) => (
                  <option key={minutes} value={String(minutes)}>
                    {words.lengths[minutes] ?? words.minutesLength(minutes)}
                  </option>
                ))}
              </Select>
            </Field>
            <Field label={words.with} error={errors.userId} help={changedToo.person === undefined ? undefined : words.changedPerson(changedToo.person)}>
              <PersonPicker
                ref={userIdRef}
                people={pickerPeople(listed)}
                youId={me.userId}
                noneLabel={current === undefined ? words.nobody : undefined}
                current={current}
                value={userId}
                onChange={(event) => {
                  set("userId", event.target.value);
                }}
              />
            </Field>
            <Field label={words.notes} error={errors.notes} help={changedToo.notes ? words.changedNotes : undefined}>
              <TextArea
                ref={notesRef}
                rows={3}
                value={values.notes}
                onChange={(event) => {
                  set("notes", event.target.value);
                }}
              />
            </Field>
            <CharacterCount value={values.notes} max={500} />
            {appointment === undefined ? (
              <>
                <p className={styles.line}>{words.reminder}</p>
                {values.type === "Sales" && <p className={styles.line}>{words.salesStage(storeName)}</p>}
              </>
            ) : (
              <>
                {savedStart !== undefined && <p className={styles.line}>{words.savedStart(savedStart)}</p>}
                {moved && <p className={styles.line}>{words.newReminder}</p>}
              </>
            )}
          </>
        )}
      </form>
    </Dialog>
  );
}

type Ask = Exclude<ChangeAppointmentStatus["status"], "Confirmed">;
const asks: Record<Ask, { title: string; text: string; yes: string; variant: "primary" | "danger" }> = {
  Showed: { title: words.askShowed, text: words.askShowedText, yes: words.yesShowed, variant: "primary" },
  NoShow: { title: words.askNoShow, text: words.askNoShowText, yes: words.yesNoShow, variant: "primary" },
  Cancelled: { title: words.askCancel, text: words.askCancelText, yes: words.yesCancel, variant: "danger" },
};

/** A status change asked from a row: Showed, No-show and Cancel ask first; Reschedule opens its own dialog. */
export type AppointmentAsk = Ask | "reschedule";

/**
 * An appointment dialog held by the list that shows the rows (Task 15 review I1), so it outlives the row: the opened appointment, its
 * store's zone, and what was asked.
 */
export interface HeldAppointmentDialog {
  ask: AppointmentAsk;
  appointment: AppointmentItem;
  zone: string;
}

/**
 * Sends a status change for `appointment` with its version and says any refusal (a change someone else made first, with Reload; one
 * the appointment no longer allows; an unclear outcome; a refusal that may mean an access change re-reads `/api/me`).
 */
function useStatusChange(appointment: AppointmentItem) {
  const change = useChangeAppointmentStatus();
  const queryClient = useQueryClient();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);

  /** Sends the change; true when it was made. */
  const run = async (status: ChangeAppointmentStatus["status"]): Promise<boolean> => {
    let done = false;
    await runOnce(async () => {
      setRefusal(undefined);
      try {
        await change.mutateAsync({ appointment, status });
        change.reset();
        toast.show(status === "Confirmed" ? words.confirmed : words.statusDone[status]);
        done = true;
      } catch (error) {
        change.reset();
        if (isSessionEnded(error)) return;
        if (isStaleWrite(error) || (error instanceof ApiError && error.status === 428)) {
          setRefusal({ title: error instanceof ApiError && error.status === 428 ? error.message : words.stale, line: words.staleAction, stale: true });
          return;
        }
        if (isConflict(error, "invalid-transition") || isConflict(error, "invalid-status")) {
          void queryClient.invalidateQueries({ queryKey: crmKeys.appointmentLists() });
          setRefusal({ title: words.cannotChange, final: true });
          return;
        }
        if (isUnclearOutcome(error)) {
          void queryClient.invalidateQueries({ queryKey: crmKeys.appointmentLists() });
          setRefusal({ title: words.unclear.title, line: workspaceWords.appointments.unclearChange });
          return;
        }
        if (mayBeAccessChange(error)) void auth.refresh();
        setRefusal({ title: words.notSaved, line: crmErrorMessage(error) });
      }
    });
    return done;
  };

  return { run, refusal, setRefusal, runOnce, pending: change.isPending, queryClient };
}

export interface AppointmentStatusActionsProps {
  appointment: AppointmentItem;
  /** The appointment's store's zone (Showed and No-show are offered by its clock). */
  zone: string;
  /** Asks the list to open a dialog (Reschedule, Showed, No-show, Cancel) for this row, with the button pressed. */
  onAsk: (ask: AppointmentAsk, opener: HTMLElement) => void;
  /** Where focus goes after Confirm (the row's heading), as the button pressed is gone. */
  focusAfter?: (() => HTMLElement | null | undefined) | undefined;
}

/**
 * What a person may do to a live appointment, as the server's table allows (Scheduled: Confirm, Showed, No-show, Cancel; Confirmed:
 * Showed, No-show, Cancel) and Reschedule, with Showed only from the start of the appointment's day and No-show only from its start;
 * nothing without `appointment.write` at the appointment's own store. Confirm runs at once (a refusal is said in the row, with Reload);
 * the others open a dialog the LIST holds (`onAsk`, `AppointmentDialogHost`), so the dialog and what was typed in it outlive the row.
 */
export function AppointmentStatusActions({ appointment, zone, onAsk, focusAfter }: AppointmentStatusActionsProps) {
  const { can, now } = useCrmArea();
  const { run, refusal, setRefusal, runOnce, pending, queryClient } = useStatusChange(appointment);
  const [reloading, setReloading] = useState(false);
  // Set by Reload (final re-review m2): where focus goes if the re-read takes this row away (a colleague moved it to another day or
  // list), the heading of the section holding the list, else the page's h1, and the row itself, found while it is still on the page.
  const afterRowGone = useRef<{ row: Element | null; section: HTMLElement | null } | undefined>(undefined);
  useLayoutEffect(
    () => () => {
      const kept = afterRowGone.current;
      if (kept === undefined) return;
      const active = document.activeElement;
      // Only when focus was in the row that goes (or was already dropped to the body with it): never taken from elsewhere.
      if (!(active === null || active === document.body || kept.row?.contains(active) === true)) return;
      const target = kept.section?.isConnected === true ? kept.section : document.querySelector<HTMLElement>("main h1");
      target?.focus();
    },
    [],
  );

  if (!can("appointment.write", appointment.rooftopId)) return null;
  if (!live(appointment.status)) return null;
  // m1: No-show only once the appointment has started; Showed from the start of its day on the store's clock (an early arrival).
  const timely = timelyChanges(appointment, zone, now().getTime());

  const reload = () =>
    runOnce(async () => {
      setReloading(true);
      try {
        const before = focusAfter?.() ?? null;
        afterRowGone.current = { row: before?.closest("li") ?? null, section: before?.closest("section")?.querySelector<HTMLElement>("h2[tabindex]") ?? null };
        await queryClient.invalidateQueries({ queryKey: crmKeys.appointmentLists() });
        // The Reload button goes with its banner: focus the row's heading first, never the document body (final review B Minor 2). If
        // the row then goes too, the effect above moves focus on.
        const heading = focusAfter?.();
        if (heading?.isConnected === true) heading.focus();
        else (afterRowGone.current.section?.isConnected === true ? afterRowGone.current.section : document.querySelector<HTMLElement>("main h1"))?.focus();
        setRefusal(undefined);
      } finally {
        setReloading(false);
      }
    });
  const busy = pending || reloading;

  return (
    <>
      {refusal !== undefined && (
        <Banner tone="bad" title={refusal.title} action={refusal.stale === true ? { label: words.reload, onClick: () => void reload() } : undefined}>
          {refusal.line !== undefined && <p>{refusal.line}</p>}
        </Banner>
      )}
      <div className={styles.actions}>
        {appointment.status === "Scheduled" && (
          <Button
            variant="secondary"
            busy={busy}
            onClick={() => {
              void run("Confirmed").then((done) => {
                if (done) focusAfter?.()?.focus();
              });
            }}
          >
            {words.confirm}
          </Button>
        )}
        <Button
          variant="secondary"
          onClick={(event) => {
            setRefusal(undefined);
            onAsk("reschedule", event.currentTarget);
          }}
        >
          {words.reschedule}
        </Button>
        {(["Showed", "NoShow", "Cancelled"] as const)
          .filter((status) => timely[status])
          .map((status) => (
            <Button
              key={status}
              variant="secondary"
              onClick={(event) => {
                setRefusal(undefined);
                onAsk(status, event.currentTarget);
              }}
            >
              {status === "Showed" ? words.showed : status === "NoShow" ? words.noShow : words.cancel}
            </Button>
          ))}
      </div>
    </>
  );
}

interface AppointmentStatusDialogProps {
  appointment: AppointmentItem;
  /** The appointment as the dialog was opened with it (said against, when it moves). */
  opened: AppointmentItem;
  /** Its store's zone: the time rule is on its clock. */
  zone: string;
  status: Ask;
  elsewhere?: Elsewhere | undefined;
  onClose: () => void;
  returnFocusTo?: (() => HTMLElement | null | undefined) | undefined;
}

/**
 * Asks before Showed, No-show or Cancel (they cannot be undone; Cancel says the customer is not told). A change someone else made first
 * is said with Reload, which reads the appointment as it is now: one that is no longer live can only be closed, and one the time rule
 * no longer allows the change for (it now starts later: Task 16 review I1) says so and offers no Yes.
 */
function AppointmentStatusDialog({ appointment: given, opened, zone, status, elsewhere, onClose, returnFocusTo }: AppointmentStatusDialogProps) {
  const { now } = useCrmArea();
  const [appointment, setAppointment] = useState(given);
  const { run, refusal, setRefusal, runOnce, pending, queryClient } = useStatusChange(appointment);
  const [reloading, setReloading] = useState(false);
  // A newer copy from the list (a push, a refetch) replaces the one opened, while it is the same appointment.
  const [seen, setSeen] = useState(given);
  if (seen !== given) {
    setSeen(given);
    if (given.id === appointment.id) setAppointment(given);
  }

  const reload = () =>
    runOnce(async () => {
      setReloading(true);
      try {
        void queryClient.invalidateQueries({ queryKey: crmKeys.appointmentLists() });
        const fresh = await readAppointment(appointment.id);
        if (fresh === undefined || !live(fresh.status)) {
          if (fresh !== undefined) setAppointment(fresh);
          setRefusal({ title: words.cannotChange, final: true });
          return;
        }
        setAppointment(fresh);
        setRefusal(undefined);
      } catch (error) {
        setRefusal({ title: words.notSaved, line: crmErrorMessage(error), stale: true });
      } finally {
        setReloading(false);
      }
    });

  const busy = pending || reloading;
  // I1: the time rule, on the appointment as the dialog knows it now (after a Reload or a newer copy from the list).
  const startsLater = live(appointment.status) && status !== "Cancelled" && !timelyChanges(appointment, zone, now().getTime())[status];
  const final = refusal?.final === true || startsLater;
  const whereNow = elsewhere?.(appointment, opened);
  const ask = asks[status];
  const notYet =
    startsLater
      ? words.notYet[status](formatDayLong(storeDayAndTime(appointment.scheduledStart, zone)?.day ?? ""), formatStoreTime(appointment.scheduledStart, zone))
      : undefined;
  return (
    <Dialog
      title={ask.title}
      description={ask.text}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        final ? null : (
          <>
            <Button variant="secondary" aria-disabled={busy ? true : undefined} onClick={onClose}>
              {words.keep}
            </Button>
            <Button
              variant={ask.variant}
              busy={pending}
              onClick={() => {
                void run(status).then((done) => {
                  if (done) onClose();
                });
              }}
            >
              {ask.yes}
            </Button>
          </>
        )
      }
    >
      <p role="status" className={styles.whereNow}>
        {whereNow}
      </p>
      {notYet !== undefined ? (
        <Banner tone="warn" title={notYet} />
      ) : (
        refusal !== undefined && (
        <Banner
          tone={final ? "warn" : "bad"}
          title={refusal.title}
          action={refusal.stale === true ? { label: words.reload, onClick: () => void reload() } : undefined}
        >
          {refusal.line !== undefined && <p>{refusal.line}</p>}
        </Banner>
        )
      )}
    </Dialog>
  );
}

export interface AppointmentDialogHostProps {
  /** The dialog open now, held by the list; undefined for none. */
  held: HeldAppointmentDialog | undefined;
  /** The appointment as the list shows it now, when it still does (a newer version replaces the held one). */
  listed: AppointmentItem | undefined;
  /**
   * Where it went (see `BookAppointmentDialogProps.elsewhere`), told also whether the list still shows it (`listed`): the Appointments
   * page says something only once its day's list no longer shows it; the workspace compares the day and the list itself.
   */
  elsewhere?: ((current: AppointmentItem, opened: AppointmentItem, listed: boolean) => string | undefined) | undefined;
  onClose: () => void;
  returnFocusTo: () => HTMLElement | null | undefined;
}

/** Renders the held dialog: Reschedule, or the asking dialog of a status change. */
export function AppointmentDialogHost({ held, listed, elsewhere, onClose, returnFocusTo }: AppointmentDialogHostProps) {
  if (held === undefined) return null;
  const isListed = listed !== undefined;
  const where: Elsewhere | undefined = elsewhere === undefined ? undefined : (current, opened) => elsewhere(current, opened, isListed);
  if (held.ask === "reschedule") {
    return (
      <BookAppointmentDialog
        storeId={held.appointment.rooftopId}
        customerId={held.appointment.customerId}
        zone={held.zone}
        appointment={held.appointment}
        elsewhere={where}
        onClose={onClose}
        returnFocusTo={returnFocusTo}
      />
    );
  }
  return (
    <AppointmentStatusDialog
      appointment={listed ?? held.appointment}
      opened={held.appointment}
      zone={held.zone}
      status={held.ask}
      elsewhere={where}
      onClose={onClose}
      returnFocusTo={returnFocusTo}
    />
  );
}
