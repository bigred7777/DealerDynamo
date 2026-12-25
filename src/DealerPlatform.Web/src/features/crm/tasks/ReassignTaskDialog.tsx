import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState, type SubmitEvent } from "react";
import { ApiError, isStaleWrite } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Dialog, ErrorState, Field, PersonPicker, Spinner, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { crmKeys } from "../crmKeys";
import { pickerPeople } from "../crmPeople";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import type { TaskItem } from "../crmTypes";
import { useReadAgain } from "../readAgain";
import { isConflict, readTask } from "../workspace/workQueries";
import { useAssignTask } from "./assignTaskWrite";
import { usePeopleAt, useTaskStores } from "./taskQueries";
import { taskWords as words } from "./taskWords";
import styles from "./Tasks.module.css";

const same = (a: string | null | undefined, b: string | null | undefined) => a != null && b != null && a.toLowerCase() === b.toLowerCase();

interface Refusal {
  title: string;
  line?: string | undefined;
  /** Someone else changed the task: Reload is offered and the choice stays. */
  stale?: boolean | undefined;
  /** Nothing more to do here (done, cancelled or gone): only Close is left. */
  final?: boolean | undefined;
}

export interface ReassignTaskDialogProps {
  task: TaskItem;
  /** The task's stores (lead's, then opportunity's; none for a task on the customer alone); undefined: the dialog reads them. */
  stores: string[] | undefined;
  onClose: () => void;
  /** Where focus goes when the dialog closes (the task's row may have left the list). */
  returnFocusTo?: (() => HTMLElement | null | undefined) | undefined;
}

/**
 * Gives a task to someone else (`assignTask`). The people offered are those the server accepts: for a lead or opportunity task, the
 * people who can be given work at the task's store (read first when the list did not need it); for a task on the customer alone,
 * anyone who can be given work at a store where the person assigns leads. The person who has it now is chosen at first (kept as "no
 * longer available" when they left), and choosing them again sends nothing.
 *
 * If-Match from the row's version. When someone changed the task first (412) nothing is saved and the choice stays; Reload reads the
 * task again: an untouched choice follows whoever has it now, and when the colleague gave it to someone else while this person chose
 * another, the dialog says so and Save sends this person's choice (never someone nobody chose). A task that is no longer open, or no
 * longer visible, leaves only Close. One save at a time; an unclear outcome says so and reads the tasks again.
 */
export function ReassignTaskDialog({ task: opened, stores: given, onClose, returnFocusTo }: ReassignTaskDialogProps) {
  const { me, stores: myStores } = useCrmArea();
  const assign = useAssignTask();
  const queryClient = useQueryClient();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const again = useReadAgain();
  const formId = useId();
  const pickerRef = useRef<HTMLSelectElement>(null);
  const [task, setTask] = useState(opened);
  // Who had the task when the form was filled (opened, then each Reload): an untouched choice follows it.
  const [baseline, setBaseline] = useState(opened.assignedUserId ?? "");
  const [chosen, setChosen] = useState(opened.assignedUserId ?? "");
  // The choice as it is now, for the Reload merge after its read (final review B Minor 5: a choice made while it reads counts).
  const chosenRef = useRef(chosen);
  useEffect(() => {
    chosenRef.current = chosen;
  }, [chosen]);
  const [fieldError, setFieldError] = useState<string | undefined>(undefined);
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);
  const [changedTo, setChangedTo] = useState<string | undefined>(undefined);
  const [reloading, setReloading] = useState(false);
  // Counts the Reloads that refilled the form: each one hands focus to the picker (the Reload button is gone with its banner), which
  // is described by the line saying who has the task now (Task 15 review m1).
  const [refilled, setRefilled] = useState(0);
  useEffect(() => {
    if (refilled > 0) pickerRef.current?.focus();
  }, [refilled]);

  const linked = task.leadId !== null || task.opportunityId !== null;
  const read = useTaskStores(task, linked && given === undefined);
  const taskStores = given ?? read.stores;
  // A task on the customer alone: anyone who can be given work where the person assigns leads (and may read who that is).
  const assignStores = myStores.filter((s) => s.permissions.includes("lead.assign") && s.permissions.includes("lead.read")).map((s) => s.rooftopId);
  const peopleStores = linked ? (taskStores ?? []) : assignStores;
  const people = usePeopleAt(peopleStores, linked ? "every" : "any", !linked || taskStores !== undefined);
  const nameOf = (id: string) => people.people?.find((p) => same(p.userId, id))?.displayName;
  const current = task.assignedUserId === null ? undefined : { id: task.assignedUserId, name: task.assignedUserDisplayName ?? words.nameUnavailable };

  /** Reads the task again (Reload, or after a 409) and merges it into the form. */
  const readAgain = async () => {
    setReloading(true);
    try {
      void queryClient.invalidateQueries({ queryKey: crmKeys.taskLists() });
      const fresh = await readTask(task.id);
      if (fresh === undefined) {
        setRefusal({ title: words.gone, final: true });
        return;
      }
      if (fresh.status !== "Open") {
        setTask(fresh);
        setRefusal({ title: words.nowDone(fresh.status), final: true });
        return;
      }
      // An untouched choice follows whoever has the task now; a choice of the person's own stays, and when someone else gave it to a
      // third person meanwhile, that is said under the field.
      const freshAssignee = fresh.assignedUserId ?? "";
      const now = chosenRef.current;
      const touched = !same(now, baseline);
      const theirs = !same(freshAssignee, baseline) && !same(freshAssignee, now);
      setChangedTo(touched && theirs ? (fresh.assignedUserDisplayName ?? nameOf(freshAssignee) ?? words.nameUnavailable) : undefined);
      if (!touched) setChosen(freshAssignee);
      setBaseline(freshAssignee);
      setTask(fresh);
      setRefusal(undefined);
      setRefilled((n) => n + 1);
    } catch (error) {
      setRefusal({ title: words.notSaved, line: crmErrorMessage(error), stale: true });
    } finally {
      setReloading(false);
    }
  };
  const reload = () => runOnce(readAgain);

  const submit = (event?: SubmitEvent<HTMLFormElement>) => {
    event?.preventDefault();
    void runOnce(async () => {
      if (chosen === "") {
        setFieldError(words.choose);
        pickerRef.current?.focus();
        return;
      }
      if (same(chosen, task.assignedUserId)) {
        setFieldError(words.samePerson);
        pickerRef.current?.focus();
        return;
      }
      setFieldError(undefined);
      setRefusal(undefined);
      try {
        await assign.mutateAsync({ task, userId: chosen });
        assign.reset();
        toast.show(words.reassigned);
        onClose();
      } catch (error) {
        assign.reset();
        if (isSessionEnded(error)) return;
        if (isStaleWrite(error) || (error instanceof ApiError && error.status === 428)) {
          setRefusal({ title: error instanceof ApiError && error.status === 428 ? error.message : words.stale, line: words.staleNext, stale: true });
          return;
        }
        if (isConflict(error, "invalid-transition")) {
          await readAgain();
          return;
        }
        if (error instanceof ApiError && error.status === 400 && error.fieldErrors?.["userId"] !== undefined) {
          // The person can no longer be given this task here: read the people again and choose again.
          const name = nameOf(chosen);
          for (const store of peopleStores) void queryClient.invalidateQueries({ queryKey: crmKeys.people(store) });
          setFieldError(name === undefined ? words.personGoneNoName : words.personGone(name));
          pickerRef.current?.focus();
          return;
        }
        if (error instanceof ApiError && error.status === 404) {
          void queryClient.invalidateQueries({ queryKey: crmKeys.taskLists() });
          setRefusal({ title: words.gone, final: true });
          return;
        }
        if (isUnclearOutcome(error)) {
          void queryClient.invalidateQueries({ queryKey: crmKeys.myDays() });
          setRefusal({ title: words.unclear, line: (await again.lists(crmKeys.taskLists())) ? words.unclearNext : words.unclearNotRead });
          return;
        }
        if (mayBeAccessChange(error)) void auth.refresh();
        setRefusal({ title: words.notSaved, line: crmErrorMessage(error) });
      }
    });
  };

  const saving = assign.isPending || again.reading;
  const busy = saving || reloading;
  const final = refusal?.final === true;
  let field;
  if (linked && taskStores === undefined) {
    field = read.failed ? <p className={styles.line}>{words.gone}</p> : <Spinner label={words.loadingPeople} showLabel />;
  } else if (people.people === undefined) {
    field = people.failed ? (
      <ErrorState title={words.peopleFailed} onRetry={people.refetch} headingLevel={3} />
    ) : (
      <Spinner label={words.loadingPeople} showLabel />
    );
  } else {
    field = (
      <>
        <Field label={words.assignedToField} help={changedTo === undefined ? undefined : words.changedPerson(changedTo)} error={fieldError} required>
          <PersonPicker
            ref={pickerRef}
            people={pickerPeople(people.people)}
            youId={me.userId}
            current={current}
            value={chosen}
            onChange={(event) => {
              setChosen(event.target.value);
              setFieldError(undefined);
            }}
          />
        </Field>
      </>
    );
  }

  return (
    <Dialog
      title={words.reassignTitle}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        final ? null : (
          <>
            <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
              {words.cancel}
            </Button>
            <Button variant="primary" type="submit" form={formId} busy={saving}>
              {words.save}
            </Button>
          </>
        )
      }
    >
      <form id={formId} className={styles.form} noValidate onSubmit={submit}>
        <p className={styles.line} dir="auto">
          {task.title}
        </p>
        {refusal !== undefined && (
          <Banner tone={final ? "warn" : "bad"} title={refusal.title} action={refusal.stale === true ? { label: words.reload, onClick: () => void reload() } : undefined}>
            {refusal.line !== undefined && <p>{refusal.line}</p>}
          </Banner>
        )}
        {!final && (
          <>
            <p className={styles.muted}>{words.reassignHelp}</p>
            {field}
          </>
        )}
      </form>
    </Dialog>
  );
}
