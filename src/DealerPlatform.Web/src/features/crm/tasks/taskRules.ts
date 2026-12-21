import type { MeRooftop, TaskItem } from "../crmTypes";
import { canChangeTask } from "../workspace/workRules";

/** Who is looking at the task list: their id, their stores and permissions (from `/api/me`). */
export interface TaskPerson {
  userId: string;
  stores: readonly MeRooftop[];
  /** `code` at the store `storeId`. */
  can: (code: string, storeId: string) => boolean;
  /** `code` at any store. */
  canAnywhere: (code: string) => boolean;
}

/** What a row offers: Complete and Cancel (`change`), and Reassign. */
export interface TaskActions {
  change: boolean;
  reassign: boolean;
}

const same = (a: string | null | undefined, b: string | null | undefined) => a != null && b != null && a.toLowerCase() === b.toLowerCase();
const storesWith = (person: TaskPerson, code: string) => person.stores.filter((s) => s.permissions.includes(code)).map((s) => s.rooftopId);

/**
 * The stores a task the person can see could belong to, as the server's visibility allows (`TaskService.Visible`): their own task is
 * at a store where they read or assign leads; someone else's only where they assign them.
 */
export function possibleStores(task: Pick<TaskItem, "assignedUserId">, person: TaskPerson): string[] {
  const own = same(task.assignedUserId, person.userId);
  const ids = own ? [...storesWith(person, "lead.read"), ...storesWith(person, "lead.assign")] : storesWith(person, "lead.assign");
  return ids.filter((id, i) => ids.findIndex((other) => same(other, id)) === i);
}

/**
 * What the server would take on `task` when its stores are known (its lead's and its opportunity's, in that order; none for a task on
 * the customer alone): Complete and Cancel as `canChangeTask` (Task 12) says; Reassign with `lead.assign` at every store of the task,
 * or anywhere for a task on the customer alone (`TaskService.AssignAsync`). Nothing on a task that is not Open.
 */
export function actionsAt(task: TaskItem, stores: readonly string[], person: TaskPerson): TaskActions {
  if (task.status !== "Open") return { change: false, reassign: false };
  const leadStore = task.leadId === null ? undefined : stores[0];
  const opportunityStore = task.opportunityId === null ? undefined : stores[task.leadId === null ? 0 : 1];
  const change = canChangeTask(task, {
    userId: person.userId,
    can: person.can,
    canAnywhere: person.canAnywhere,
    leads: task.leadId !== null && leadStore !== undefined ? [{ id: task.leadId, rooftopId: leadStore }] : [],
    opportunities: task.opportunityId !== null && opportunityStore !== undefined ? [{ id: task.opportunityId, rooftopId: opportunityStore }] : [],
  });
  const linked = task.leadId !== null || task.opportunityId !== null;
  const reassign = linked ? stores.length > 0 && stores.every((store) => person.can("lead.assign", store)) : person.canAnywhere("lead.assign");
  return { change, reassign };
}

/**
 * What a row offers when that does not depend on which store the task is at, so no read is needed: always for a task on the customer
 * alone; for a lead or opportunity task, when every store it could be at gives the same answer (a person with one store, or the same
 * role everywhere). Undefined when the answer depends on the store: then the task's lead or opportunity is read for it.
 */
export function actionsWithoutStore(task: TaskItem, person: TaskPerson): TaskActions | undefined {
  if (task.status !== "Open") return { change: false, reassign: false };
  if (task.leadId === null && task.opportunityId === null) return actionsAt(task, [], person);
  const answers = possibleStores(task, person).map((store) => actionsAt(task, task.leadId !== null && task.opportunityId !== null ? [store, store] : [store], person));
  const first = answers[0];
  if (first === undefined) return { change: false, reassign: false };
  return answers.every((a) => a.change === first.change && a.reassign === first.reassign) ? first : undefined;
}
