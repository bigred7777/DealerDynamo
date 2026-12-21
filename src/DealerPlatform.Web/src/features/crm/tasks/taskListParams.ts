import { storeDayRange, storeToday } from "../crmTime";

/** The task statuses the Status filter offers (the server's), Open first. */
export const taskStatuses = ["Open", "Completed", "Cancelled"] as const;
export type TaskStatusFilter = (typeof taskStatuses)[number];

/** When the tasks listed are due: any time, before the end of the store's today, or before its start. */
export const dueFilters = ["", "todayOrOverdue", "overdue"] as const;
export type DueFilter = (typeof dueFilters)[number];

/**
 * The Tasks list's filters and page (design 5.2 screen 8). `whose` is "me" or another person's user id (a person with `lead.assign`
 * somewhere; the server answers 403 otherwise). They live in the page's state and the area's memory only, never in the address,
 * storage or history state; the one exception is My day's "See all" link, whose `due=today` is read once (`presetFrom`) and then taken
 * out of the address. Tasks ignore the store selector: the store only decides which day is "today".
 */
export interface TaskFilters {
  whose: string;
  status: TaskStatusFilter;
  due: DueFilter;
  page: number;
}

/** The list's page size (the server's default). */
export const taskPageSize = 25;

export const defaultTaskFilters: TaskFilters = { whose: "me", status: "Open", due: "", page: 1 };

/**
 * The filters an address brings: only My day's `due=today` (its tasks: mine, open, due today or overdue), page 1. Undefined for any
 * other address. A person or a status is never taken from an address.
 */
export function presetFrom(search: string): TaskFilters | undefined {
  return new URLSearchParams(search).get("due") === "today" ? { ...defaultTaskFilters, due: "todayOrOverdue" } : undefined;
}

/** The filters a person may use: another person's tasks only for someone who may see them (`lead.assign` somewhere). */
export function allowedTaskFilters(filters: TaskFilters, canPickPeople: boolean): TaskFilters {
  return filters.whose !== "me" && !canPickPeople ? { ...filters, whose: "me", page: 1 } : filters;
}

/** Whether a filter other than whose tasks is set (Clear filters is offered). */
export function anyTaskFilter(filters: TaskFilters): boolean {
  return filters.status !== "Open" || filters.due !== "";
}

/** Whether two filter sets list the same tasks (pages of one list). */
export function samePagesOf(a: TaskFilters, b: TaskFilters): boolean {
  return a.whose === b.whose && a.status === b.status && a.due === b.due;
}

/** The store's today as `[from, to)` instants: "Overdue" is before `from`, "Today" before `to`. */
export function todayRange(now: Date, zone: string): { from: string; to: string } {
  return storeDayRange(storeToday(now, zone), zone);
}

export interface TaskListQuery {
  assignedTo: string;
  status: TaskStatusFilter;
  dueBefore?: string;
  page: number;
  pageSize: number;
}

/**
 * The `listTasks` query for the filters. "Today or overdue" is due before the end of the store's today, "Overdue" before its start
 * (the server's `dueBefore` is strict and leaves out tasks with no due date, as My day does).
 */
export function taskListQuery(filters: TaskFilters, today: { from: string; to: string }): TaskListQuery {
  const dueBefore = filters.due === "todayOrOverdue" ? today.to : filters.due === "overdue" ? today.from : undefined;
  return {
    assignedTo: filters.whose,
    status: filters.status,
    ...(dueBefore === undefined ? {} : { dueBefore }),
    page: filters.page,
    pageSize: taskPageSize,
  };
}

export type TaskGroup = "overdue" | "today" | "later" | "none";

/** Where an open task goes on the list: overdue (before the store's today), today, later, or no due date. */
export function groupOf(dueAt: string | null, today: { from: string; to: string }): TaskGroup {
  if (dueAt === null) return "none";
  const due = Date.parse(dueAt);
  if (due < Date.parse(today.from)) return "overdue";
  if (due < Date.parse(today.to)) return "today";
  return "later";
}
