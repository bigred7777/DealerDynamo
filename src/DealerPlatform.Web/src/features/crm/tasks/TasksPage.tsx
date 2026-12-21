import { useEffect, useId, useRef, useState, type ReactNode, type SubmitEvent } from "react";
import { Link, useLocation, useNavigate } from "react-router";
import { ApiError } from "../../../api/problem";
import { paths } from "../../../app/paths";
import { useAuth } from "../../../app/useAuth";
import { Button, ErrorState, Field, Pager, PersonPicker, Pill, Select, Spinner } from "../../../ui";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { pickerPeople } from "../crmPeople";
import { crmErrorMessage } from "../crmProblems";
import { formatStoreDateTime, formatStoreTime } from "../crmTime";
import type { TaskItem } from "../crmTypes";
import { ChooseCustomerDialog } from "../customers/ChooseCustomerDialog";
import { AddTaskDialog, CancelTaskDialog, CompleteTaskDialog } from "../workspace/TaskDialogs";
import { workspaceWords } from "../workspace/workspaceWords";
import { ReassignTaskDialog } from "./ReassignTaskDialog";
import {
  allowedTaskFilters,
  anyTaskFilter,
  defaultTaskFilters,
  dueFilters,
  groupOf,
  presetFrom,
  taskStatuses,
  todayRange,
  type TaskFilters,
  type TaskGroup,
} from "./taskListParams";
import { usePeopleAt, useRowRules, useTaskList } from "./taskQueries";
import type { TaskPerson } from "./taskRules";
import { storeList, taskWords as words } from "./taskWords";
import styles from "./Tasks.module.css";

const same = (a: string | null | undefined, b: string | null | undefined) => a != null && b != null && a.toLowerCase() === b.toLowerCase();
const typeWords = workspaceWords.tasks.types;

/** The dialog open on the page, and for a row the button that opened it and the row's place (focus follows when the row leaves). */
type PageDialog =
  | { kind: "pick" }
  | { kind: "add"; customer: { id: string; name: string } }
  | { kind: "complete" | "cancel" | "reassign"; task: TaskItem; stores: string[] | undefined; index: number; page: number; opener: HTMLElement | null };

/**
 * The Tasks page (design 5.2 screen 8, `/crm/tasks`, `lead.read` at any store). Tasks are the person's own and ignore the store
 * selector (design 5.1, 10 item 9); the selected store only gives the clock "today" is read on (My day's rule). A person who assigns
 * leads somewhere may list someone else's tasks ("Whose tasks"): the server then lists that person's tasks at the stores where this
 * person assigns, and their tasks on a customer alone, and the page says so. Open tasks are grouped Overdue, Today, Later and No due
 * date, soonest due first (the server's order), 25 to a page; Completed and Cancelled are their own lists.
 *
 * Complete, Cancel and Reassign follow the server's rule at the task's own store (its lead's or opportunity's; "anywhere" for a task on
 * the customer alone), never the selected store: where that depends on which store, the task's lead or opportunity is read and nothing
 * is offered until it answers. Add task finds the customer first (it needs `customer.read`) and links the task to the customer alone.
 * Filters and the page live in this page's state and the area's memory only; My day's "See all" brings `due=today` once.
 */
export function TasksPage() {
  const { me, store, storeZone, can, canAnywhere, now, taskFilters } = useCrmArea();
  const location = useLocation();
  const navigate = useNavigate();
  const auth = useAuth();
  const canPickPeople = canAnywhere("lead.assign");
  const [applied, setApplied] = useState<TaskFilters>(() => allowedTaskFilters(presetFrom(location.search) ?? taskFilters.read(), canPickPeople));
  const [typed, setTyped] = useState<TaskFilters>(applied);
  const [dialog, setDialog] = useState<PageDialog | undefined>(undefined);
  // Counts the times the list moved back a page by itself (I2): focus goes to that page's last task once it is shown, once each time.
  const [movedBack, setMovedBack] = useState(0);
  const focusedFor = useRef(0);
  const statusRef = useRef<HTMLSelectElement>(null);
  const addRef = useRef<HTMLButtonElement>(null);
  const listsId = useId();

  // Someone who can no longer list other people's tasks (a permission changed) goes back to their own (adjusted during render).
  if (!canPickPeople && applied.whose !== "me") {
    const own = allowedTaskFilters(applied, false);
    setApplied(own);
    setTyped(own);
  }

  // The filters are kept in memory as they change (never anywhere else).
  useEffect(() => {
    taskFilters.keep(applied);
  }, [applied, taskFilters]);

  // My day's link (or any address with values) is taken out of the address once read: nothing about the list stays there.
  useEffect(() => {
    if (location.search !== "") void navigate(paths.crm.tasks, { replace: true });
  }, [location.search, navigate]);

  const today = todayRange(now(), storeZone);
  const list = useTaskList(applied, today);
  const person: TaskPerson = { userId: me.userId, stores: me.rooftops, can: (code, storeId) => can(code, storeId), canAnywhere };
  const rules = useRowRules(list.data?.items ?? [], person);
  // The people whose tasks a manager may list: anyone who can be given work where they assign leads (and may read who that is).
  const assignStores = me.rooftops.filter((s) => s.permissions.includes("lead.assign") && s.permissions.includes("lead.read"));
  const people = usePeopleAt(
    assignStores.map((s) => s.rooftopId),
    "any",
    canPickPeople,
  );
  const others = (people.people ?? []).filter((p) => !same(p.userId, me.userId));

  // A 403 on someone else's list means the person lost lead.assign a moment ago: read who they are again, once.
  const forbidden = list.error instanceof ApiError && list.error.status === 403 && applied.whose !== "me";
  const rechecked = useRef(false);
  useEffect(() => {
    if (!forbidden || rechecked.current) return;
    rechecked.current = true;
    void auth.refresh();
  }, [forbidden, auth]);

  const apply = (next: TaskFilters) => {
    setApplied(next);
    setTyped(next);
  };
  const onShow = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    apply(allowedTaskFilters({ ...typed, page: 1 }, canPickPeople));
  };
  const clear = () => {
    apply({ ...defaultTaskFilters, whose: applied.whose });
    statusRef.current?.focus();
  };

  // m5: someone else's name once the people have answered (nothing said about them until then); the stores named are every store where
  // the person assigns leads, as the server lists that person's tasks there.
  const choosingOther = applied.whose !== "me";
  const peopleKnown = people.people !== undefined || people.failed;
  const whoseName = !choosingOther || !peopleKnown ? undefined : (others.find((p) => same(p.userId, applied.whose))?.displayName ?? words.nameUnavailable);
  const listedStores = me.rooftops.filter((s) => s.permissions.includes("lead.assign")).map((s) => s.name);
  const lead = !canPickPeople ? words.onlyYours : !choosingOther ? words.yours : whoseName === undefined ? undefined : words.theirs(whoseName, storeList(listedStores));
  // m4: tasks come from every store, so when those stores are in more than one zone the zone the times are read in is always named.
  const taskZones = new Set(me.rooftops.filter((s) => s.permissions.includes("lead.read")).map((s) => s.timeZone));

  /**
   * After a row leaves the list: the next row's first action, else the page's heading; the opener while it is still on the page. When
   * the list moved back a page meanwhile (I2: the row was the last one on its page), that page's last row.
   */
  const shownPage = useRef(applied.page);
  useEffect(() => {
    shownPage.current = applied.page;
  }, [applied.page]);
  const focusAfterChange = (index: number, page: number, opener: HTMLElement | null) => () => {
    if (opener?.isConnected === true) return undefined;
    const rows = [...(document.getElementById(listsId)?.querySelectorAll<HTMLElement>("[data-task-row]") ?? [])];
    const next = page === shownPage.current ? (rows[index] ?? rows.at(-1)) : rows.at(-1);
    return next?.querySelector<HTMLElement>("button") ?? document.querySelector<HTMLElement>("main h1");
  };

  const customerOf = (task: TaskItem): ReactNode => {
    const name = task.customerDisplayName === null || task.customerDisplayName.trim() === "" ? words.customerNoName : task.customerDisplayName;
    if (task.leadId !== null) return <Link to={paths.crm.lead(task.leadId)}>{name}</Link>;
    if (task.customerId !== null && canAnywhere("customer.read")) return <Link to={paths.crm.customer(task.customerId)}>{name}</Link>;
    return <span>{name}</span>;
  };

  const dueOf = (task: TaskItem, group: TaskGroup | undefined): ReactNode => {
    if (task.dueAt === null) return <span>{words.noDue}</span>;
    if (group === "overdue") return <span className={styles.overdue}>{words.overdue(formatStoreDateTime(task.dueAt, storeZone))}</span>;
    if (group === "today") return <span>{words.dueToday(formatStoreTime(task.dueAt, storeZone))}</span>;
    return <span>{words.dueOn(formatStoreDateTime(task.dueAt, storeZone))}</span>;
  };

  let position = 0;
  const rowOf = (task: TaskItem, group: TaskGroup | undefined) => {
    const index = position++;
    const titleId = `${listsId}-${task.id}`;
    const rule = rules(task);
    const open = (kind: "complete" | "cancel" | "reassign") => (event: { currentTarget: HTMLElement }) => {
      setDialog({ kind, task, stores: rule.stores, index, page: applied.page, opener: event.currentTarget });
    };
    return (
      <li key={task.id} className={styles.row} data-task-row="">
        <div className={styles.rowTop}>
          <h3 id={titleId} tabIndex={-1} className={styles.title} dir="auto">
            {task.title}
          </h3>
          {task.priority === "High" && <Pill tone="warn">{words.highPriority}</Pill>}
          {task.status === "Cancelled" && <Pill tone="neutral">{words.cancelled}</Pill>}
        </div>
        <p className={styles.facts}>
          <span className={styles.wrap}>{customerOf(task)}</span>
          {task.status === "Completed" && task.completedAt !== null ? <span>{words.completedOn(formatStoreDateTime(task.completedAt, storeZone))}</span> : dueOf(task, group)}
          <span>{typeWords[task.type]}</span>
        </p>
        {rule.actions !== undefined && (rule.actions.change || rule.actions.reassign) && (
          <div className={styles.actions}>
            {rule.actions.change && (
              <>
                <Button variant="secondary" aria-describedby={titleId} onClick={open("complete")}>
                  {words.complete}
                </Button>
                <Button variant="secondary" aria-describedby={titleId} onClick={open("cancel")}>
                  {words.cancelTask}
                </Button>
              </>
            )}
            {rule.actions.reassign && (
              <Button variant="secondary" aria-describedby={titleId} onClick={open("reassign")}>
                {words.reassign}
              </Button>
            )}
          </div>
        )}
      </li>
    );
  };

  const data = list.data;
  // Task 15 review I2: a page past the end (its last tasks were completed, cancelled or reassigned) moves back to the last page that
  // has any (adjusted during render); focus then goes to that page's last task once it is shown.
  if (data !== undefined && data.items.length === 0 && data.total > 0 && applied.page > 1) {
    const last = Math.max(1, Math.ceil(data.total / data.pageSize));
    if (last !== applied.page) {
      setApplied((current) => ({ ...current, page: last }));
      setTyped((current) => ({ ...current, page: last }));
      setMovedBack((n) => n + 1);
    }
  }
  useEffect(() => {
    if (focusedFor.current === movedBack || data === undefined || data.items.length === 0 || list.isPlaceholderData) return;
    focusedFor.current = movedBack;
    const active = document.activeElement;
    // Only when focus was left on the page (the heading or nothing), never taken from where the person has moved it.
    if (active !== null && active !== document.body && active !== document.querySelector("main h1")) return;
    const rows = [...(document.getElementById(listsId)?.querySelectorAll<HTMLElement>("[data-task-row]") ?? [])];
    rows.at(-1)?.querySelector<HTMLElement>("button, h3")?.focus();
  }, [movedBack, data, list.isPlaceholderData, listsId]);

  let body;
  if (data === undefined) {
    body = list.isError ? (
      <ErrorState title={words.failed} detail={crmErrorMessage(list.error)} onRetry={() => void list.refetch()} />
    ) : (
      <Spinner label={words.loading} showLabel />
    );
  } else if (data.total === 0) {
    if (applied.due !== "") body = null;
    else if (choosingOther) body = whoseName === undefined ? null : <p className={styles.note}>{words.theirEmpty(whoseName)}</p>;
    else body = <p className={styles.note}>{applied.status === "Open" ? words.emptyOpen : applied.status === "Completed" ? words.emptyCompleted : words.emptyCancelled}</p>;
  } else {
    let lists: ReactNode;
    if (applied.status === "Open") {
      // Consecutive tasks of one group share a heading (the server's order keeps each group together on a page).
      const groups: { group: TaskGroup; tasks: TaskItem[] }[] = [];
      for (const task of data.items) {
        const group = groupOf(task.dueAt, today);
        const last = groups.at(-1);
        if (last?.group === group) last.tasks.push(task);
        else groups.push({ group, tasks: [task] });
      }
      lists = groups.map(({ group, tasks }) => (
        <section key={group} className={styles.group} aria-labelledby={`${listsId}-${group}`}>
          <h2 id={`${listsId}-${group}`} className={group === "overdue" ? styles.overdueHeading : styles.groupHeading}>
            {words.groups[group]}
          </h2>
          <ul aria-label={words.list(words.groups[group])} className={styles.list}>
            {tasks.map((task) => rowOf(task, group))}
          </ul>
        </section>
      ));
    } else {
      lists = (
        <section className={styles.group} aria-labelledby={`${listsId}-done`}>
          <h2 id={`${listsId}-done`} className={styles.groupHeading}>
            {words.statuses[applied.status]}
          </h2>
          <ul aria-label={words.doneList} className={styles.list}>
            {data.items.map((task) => rowOf(task, undefined))}
          </ul>
        </section>
      );
    }
    body = (
      <>
        <p className={styles.note}>{words.order}</p>
        <div id={listsId} className={styles.groups}>
          {lists}
        </div>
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

  const status = data === undefined ? "" : data.total === 0 ? (applied.due !== "" ? words.noMatch : "") : words.count(data.total);
  const canAdd = canAnywhere("lead.write") && canAnywhere("customer.read");

  return (
    <div className={styles.page}>
      <CrmPageHeader
        title={words.title}
        alwaysNameZone={taskZones.size > 1}
        actions={
          canAdd ? (
            <Button
              ref={addRef}
              variant="primary"
              onClick={() => {
                setDialog({ kind: "pick" });
              }}
            >
              {words.addTask}
            </Button>
          ) : undefined
        }
      >
        {lead !== undefined && <p className={styles.subline}>{lead}</p>}
        {!canAnywhere("lead.write") && <p className={styles.subline}>{words.readOnly}</p>}
      </CrmPageHeader>
      <form aria-label={words.filters} className={styles.filters} onSubmit={onShow} noValidate>
        {canPickPeople && (
          <div className={styles.filter}>
            <Field label={words.whose}>
              <PersonPicker
                people={pickerPeople(others)}
                noneLabel={words.mine}
                current={typed.whose === "me" || whoseName === undefined ? undefined : { id: typed.whose, name: whoseName }}
                value={typed.whose === "me" ? "" : typed.whose}
                onChange={(event) => {
                  const value = event.target.value;
                  setTyped((current) => ({ ...current, whose: value === "" ? "me" : value }));
                }}
              />
            </Field>
          </div>
        )}
        <div className={styles.filter}>
          <Field label={words.status}>
            <Select
              ref={statusRef}
              value={typed.status}
              onChange={(event) => {
                const value = event.target.value;
                setTyped((current) => ({ ...current, status: taskStatuses.find((s) => s === value) ?? "Open" }));
              }}
            >
              {taskStatuses.map((s) => (
                <option key={s} value={s}>
                  {words.statuses[s]}
                </option>
              ))}
            </Select>
          </Field>
        </div>
        <div className={styles.filter}>
          <Field label={words.due}>
            <Select
              value={typed.due}
              onChange={(event) => {
                const value = event.target.value;
                setTyped((current) => ({ ...current, due: dueFilters.find((d) => d === value) ?? "" }));
              }}
            >
              {dueFilters.map((d) => (
                <option key={d} value={d}>
                  {words.dueChoices[d]}
                </option>
              ))}
            </Select>
          </Field>
        </div>
        <div className={styles.filterButtons}>
          <Button variant="secondary" type="submit">
            {words.show}
          </Button>
          {anyTaskFilter(applied) && (
            <Button variant="link" onClick={clear}>
              {words.clear}
            </Button>
          )}
        </div>
      </form>
      {people.failed && <p className={styles.muted}>{words.peopleFailed}</p>}
      {/* Always present, so a new list's outcome is announced; empty (and out of the flow) while it loads. */}
      <p role="status" className={styles.status} data-testid="tasks-status">
        {status}
      </p>
      {body}
      {dialog?.kind === "pick" && (
        <ChooseCustomerDialog
          title={words.pickTitle}
          onPick={(customer) => {
            setDialog({ kind: "add", customer });
          }}
          onClose={() => {
            setDialog(undefined);
          }}
        />
      )}
      {dialog?.kind === "add" && (
        <AddTaskDialog
          link={{ customerId: dialog.customer.id }}
          storeId={store.rooftopId}
          zone={storeZone}
          canAssign={can("lead.assign")}
          forCustomer={dialog.customer.name}
          returnFocusTo={() => addRef.current}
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
          returnFocusTo={focusAfterChange(dialog.index, dialog.page, dialog.opener)}
        />
      )}
      {dialog?.kind === "cancel" && (
        <CancelTaskDialog
          task={dialog.task}
          onClose={() => {
            setDialog(undefined);
          }}
          returnFocusTo={focusAfterChange(dialog.index, dialog.page, dialog.opener)}
        />
      )}
      {dialog?.kind === "reassign" && (
        <ReassignTaskDialog
          task={dialog.task}
          stores={dialog.stores}
          onClose={() => {
            setDialog(undefined);
          }}
          returnFocusTo={focusAfterChange(dialog.index, dialog.page, dialog.opener)}
        />
      )}
    </div>
  );
}
