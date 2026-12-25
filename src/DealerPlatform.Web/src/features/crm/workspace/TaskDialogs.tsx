import { useQueryClient } from "@tanstack/react-query";
import { useId, useRef, useState, type SubmitEvent } from "react";
import { ApiError, isStaleWrite } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, CharacterCount, DateInput, Dialog, Field, PersonPicker, Select, TextArea, TextInput, TimeInput, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { crmKeys } from "../crmKeys";
import { pickerPeople, useAssignablePeople } from "../crmPeople";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import { formatDayLong, formatTimeOfDay, storeToday, zoneName } from "../crmTime";
import type { TaskItem } from "../crmTypes";
import { useReadAgain } from "../readAgain";
import { useCancelTask, useCompleteTask, useCreateTask, type TaskPriority, type TaskType } from "./taskWrites";
import { checkOutcome, checkTask, type TaskField } from "./workForms";
import { isConflict, readTask } from "./workQueries";
import { workspaceWords } from "./workspaceWords";
import styles from "./Work.module.css";

const words = workspaceWords.tasks;

interface Refusal {
  title: string;
  line: string | undefined;
  /** Someone else changed the task: Reload is offered and what was typed stays. */
  stale?: boolean | undefined;
  /** Nothing more to do here (done, cancelled or gone): the confirming button goes. */
  final?: boolean | undefined;
}

export interface AddTaskDialogProps {
  /** A lead page links its lead; a customer page the customer alone (never its open lead). */
  link: { customerId: string } | { leadId: string };
  /** The store acted for: whose people "Assigned to" lists. */
  storeId: string;
  /** The zone the due day and time are on (tasks have no store: the acting store's, or the selected store's on the Tasks page). */
  zone: string;
  /** `lead.assign` where the task is given: "Assigned to" is offered (else it is the person's own). */
  canAssign: boolean;
  /** The customer's name, said as "For {name}" where nothing else on screen says whom the task is for (Task 15's Tasks page). */
  forCustomer?: string | undefined;
  onClose: () => void;
  /** Where focus goes when the dialog closes (Task 15: the button that opened the customer search before it). */
  returnFocusTo?: (() => HTMLElement | null | undefined) | undefined;
}

const types: readonly TaskType[] = ["Call", "Email", "Sms", "Visit", "Other"];
const priorities: readonly TaskPriority[] = ["Low", "Normal", "High"];

/**
 * Adds a task (design 5.3): title, type, priority, a due day and time on the store's clock (both asked; a day before today is
 * refused), and for a manager whom it is for. Sent with `createTask`; nothing is sent twice by a double click, and an unclear failure
 * says so and reads the tasks again. Reused by Task 15's Tasks page with its own link, store and zone.
 */
export function AddTaskDialog({ link, storeId, zone, canAssign, forCustomer, onClose, returnFocusTo }: AddTaskDialogProps) {
  const { now, viewerZone, me } = useCrmArea();
  const create = useCreateTask();
  const queryClient = useQueryClient();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const formId = useId();
  const people = useAssignablePeople(storeId, canAssign);
  const today = storeToday(now(), zone);
  const [values, setValues] = useState({ title: "", type: "Call" as TaskType, priority: "Normal" as TaskPriority, day: today, time: "17:00", assignee: me.userId });
  const [errors, setErrors] = useState<Partial<Record<TaskField | "assignee", string>>>({});
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);
  const titleRef = useRef<HTMLInputElement>(null);
  const dayRef = useRef<HTMLInputElement>(null);
  const timeRef = useRef<HTMLInputElement>(null);
  const assigneeRef = useRef<HTMLSelectElement>(null);
  const set = <K extends keyof typeof values>(key: K, value: (typeof values)[K]) => {
    setValues((current) => ({ ...current, [key]: value }));
  };

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    void runOnce(async () => {
      const checked = checkTask(values, today, zone);
      if (!checked.ok) {
        setErrors(checked.errors);
        const first = (["title", "day", "time"] as const).find((field) => checked.errors[field] !== undefined);
        if (first !== undefined) ({ title: titleRef, day: dayRef, time: timeRef })[first].current?.focus();
        return;
      }
      setErrors({});
      setRefusal(undefined);
      const assignedUserId = canAssign && values.assignee.toLowerCase() !== me.userId.toLowerCase() ? values.assignee : undefined;
      try {
        await create.mutateAsync({ ...checked.value, type: values.type, priority: values.priority, assignedUserId, link });
        create.reset();
        toast.show(words.added);
        onClose();
      } catch (error) {
        create.reset();
        if (isSessionEnded(error)) return;
        if (isUnclearOutcome(error)) {
          void queryClient.invalidateQueries({ queryKey: crmKeys.taskLists() });
          setRefusal({ title: words.unclear.title, line: words.unclear.next });
          return;
        }
        if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined && "assignedUserId" in error.fieldErrors) {
          void queryClient.invalidateQueries({ queryKey: crmKeys.people(storeId) });
          setErrors({ assignee: words.personGone });
          assigneeRef.current?.focus();
          return;
        }
        if (mayBeAccessChange(error)) void auth.refresh();
        setRefusal({ title: words.notSaved, line: crmErrorMessage(error) });
      }
    });
  };

  const echoTime = values.time === "" ? "" : zone === viewerZone ? formatTimeOfDay(values.time) : words.zoneEcho(formatTimeOfDay(values.time), zoneName(zone));
  const busy = create.isPending;

  return (
    <Dialog
      title={words.addTitle}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
            {workspaceWords.log.cancel}
          </Button>
          <Button variant="primary" type="submit" form={formId} busy={busy}>
            {words.save}
          </Button>
        </>
      }
    >
      <form id={formId} className={styles.form} noValidate onSubmit={submit}>
        {forCustomer !== undefined && <p className={styles.line}>{workspaceWords.forCustomer(forCustomer)}</p>}
        {refusal !== undefined && (
          <Banner tone="bad" title={refusal.title}>
            {refusal.line !== undefined && <p>{refusal.line}</p>}
          </Banner>
        )}
        <Field label={words.title} error={errors.title} required>
          <TextInput
            ref={titleRef}
            value={values.title}
            autoComplete="off"
            onChange={(event) => {
              set("title", event.target.value);
            }}
          />
        </Field>
        <CharacterCount value={values.title} max={200} />
        <div className={styles.pair}>
          <Field label={words.type}>
            <Select
              value={values.type}
              onChange={(event) => {
                set("type", event.target.value as TaskType);
              }}
            >
              {types.map((type) => (
                <option key={type} value={type}>
                  {words.types[type]}
                </option>
              ))}
            </Select>
          </Field>
          <Field label={words.priority}>
            <Select
              value={values.priority}
              onChange={(event) => {
                set("priority", event.target.value as TaskPriority);
              }}
            >
              {priorities.map((priority) => (
                <option key={priority} value={priority}>
                  {words.priorities[priority]}
                </option>
              ))}
            </Select>
          </Field>
        </div>
        <div className={styles.pair}>
          <Field label={words.dueDay} error={errors.day} required>
            <DateInput
              ref={dayRef}
              min={today}
              value={values.day}
              echo={formatDayLong(values.day)}
              onChange={(event) => {
                set("day", event.target.value);
              }}
            />
          </Field>
          <Field label={words.dueTime} error={errors.time} required>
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
        {canAssign && (
          <Field label={words.assignedTo} error={errors.assignee}>
            <PersonPicker
              ref={assigneeRef}
              people={pickerPeople(people.data ?? [])}
              youId={me.userId}
              current={{ id: me.userId, name: me.displayName }}
              value={values.assignee}
              onChange={(event) => {
                set("assignee", event.target.value);
              }}
            />
          </Field>
        )}
      </form>
    </Dialog>
  );
}

export interface ChangeTaskDialogProps {
  task: TaskItem;
  onClose: () => void;
  /** Where focus goes when the dialog closes (the task's row may be gone after the re-read). */
  returnFocusTo?: (() => HTMLElement | null | undefined) | undefined;
}

/**
 * Completes or cancels a task with If-Match from the row's version. When someone else changed it first (412) nothing is saved, what
 * was typed stays, and Reload reads the task again (`getTask`): still Open, the person goes on; done, cancelled or no longer theirs to
 * see, the dialog says so and only Close is left.
 */
function ChangeTaskDialog({ task: opened, onClose, returnFocusTo, completing }: ChangeTaskDialogProps & { completing: boolean }) {
  const complete = useCompleteTask();
  const cancel = useCancelTask();
  const write = completing ? complete : cancel;
  const queryClient = useQueryClient();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const again = useReadAgain();
  const formId = useId();
  const [task, setTask] = useState(opened);
  const [outcome, setOutcome] = useState("");
  const [outcomeError, setOutcomeError] = useState<string | undefined>(undefined);
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);
  const [reloading, setReloading] = useState(false);
  const outcomeRef = useRef<HTMLTextAreaElement>(null);

  /** Reads the task again and says what became of it; true when it can still be changed. */
  const refresh = async (): Promise<boolean> => {
    void queryClient.invalidateQueries({ queryKey: crmKeys.taskLists() });
    const fresh = await readTask(task.id);
    if (fresh === undefined) {
      setRefusal({ title: words.gone, line: undefined, final: true });
      return false;
    }
    setTask(fresh);
    if (fresh.status !== "Open") {
      setRefusal({ title: fresh.status === "Completed" ? words.alreadyCompleted : words.alreadyCancelled, line: undefined, final: true });
      return false;
    }
    setRefusal(undefined);
    return true;
  };

  const reload = () =>
    runOnce(async () => {
      setReloading(true);
      try {
        await refresh();
      } catch (error) {
        setRefusal({ title: words.notSaved, line: crmErrorMessage(error), stale: true });
      } finally {
        setReloading(false);
      }
    });

  const submit = (event?: SubmitEvent<HTMLFormElement>) => {
    event?.preventDefault();
    void runOnce(async () => {
      let sentOutcome: string | undefined;
      if (completing) {
        const checked = checkOutcome(outcome);
        if (!checked.ok) {
          setOutcomeError(checked.errors.outcome);
          outcomeRef.current?.focus();
          return;
        }
        setOutcomeError(undefined);
        sentOutcome = checked.value;
      }
      setRefusal(undefined);
      try {
        await write.mutateAsync({ task, outcome: sentOutcome });
        write.reset();
        toast.show(completing ? words.completed : words.cancelled);
        onClose();
      } catch (error) {
        write.reset();
        if (isSessionEnded(error)) return;
        if (isStaleWrite(error) || (error instanceof ApiError && error.status === 428)) {
          // 412: changed by someone else; 428: sent without a version (the app's own words). Either way: Reload, then again.
          setRefusal({ title: error instanceof ApiError && error.status === 428 ? error.message : words.stale, line: words.staleNext, stale: true });
          return;
        }
        if (isConflict(error, "invalid-transition") || (error instanceof ApiError && error.status === 404)) {
          try {
            await refresh();
          } catch {
            setRefusal({ title: words.gone, line: undefined, final: true });
          }
          return;
        }
        if (isUnclearOutcome(error)) {
          setRefusal({ title: words.unclear.title, line: (await again.lists(crmKeys.taskLists())) ? words.unclearChange : words.unclearNotRead });
          return;
        }
        if (mayBeAccessChange(error)) void auth.refresh();
        setRefusal({ title: words.notSaved, line: crmErrorMessage(error) });
      }
    });
  };

  const saving = write.isPending || again.reading;
  const busy = saving || reloading;
  const final = refusal?.final === true;
  return (
    <Dialog
      title={completing ? words.completeTitle : words.cancelTitle}
      description={completing ? undefined : words.cancelText}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        final ? null : (
          <>
            <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
              {completing ? workspaceWords.log.cancel : words.keep}
            </Button>
            {completing ? (
              <Button variant="primary" type="submit" form={formId} busy={saving}>
                {words.complete}
              </Button>
            ) : (
              <Button
                variant="danger"
                busy={saving}
                onClick={() => {
                  submit();
                }}
              >
                {words.cancelTask}
              </Button>
            )}
          </>
        )
      }
    >
      <form id={formId} className={styles.form} noValidate onSubmit={submit}>
        <p className={styles.line}>{task.title}</p>
        {refusal !== undefined && (
          <Banner tone={refusal.final === true ? "warn" : "bad"} title={refusal.title} action={refusal.stale === true ? { label: words.reload, onClick: () => void reload() } : undefined}>
            {refusal.line !== undefined && <p>{refusal.line}</p>}
          </Banner>
        )}
        {completing && !final && (
          <>
            <Field label={words.outcome} error={outcomeError}>
              <TextArea
                ref={outcomeRef}
                rows={3}
                value={outcome}
                onChange={(event) => {
                  setOutcome(event.target.value);
                }}
              />
            </Field>
            <CharacterCount value={outcome} max={200} />
          </>
        )}
      </form>
    </Dialog>
  );
}

export function CompleteTaskDialog(props: ChangeTaskDialogProps) {
  return <ChangeTaskDialog {...props} completing />;
}

export function CancelTaskDialog(props: ChangeTaskDialogProps) {
  return <ChangeTaskDialog {...props} completing={false} />;
}
