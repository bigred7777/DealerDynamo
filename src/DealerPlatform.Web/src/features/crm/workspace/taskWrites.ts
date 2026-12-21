import { useQueryClient } from "@tanstack/react-query";
import { ifMatchFromRowVersion } from "../../../api/etag";
import { toApiError } from "../../../api/problem";
import { useAppMutation } from "../../../api/useAppMutation";
import { crmKeys } from "../crmKeys";
import type { TaskItem } from "../crmTypes";

export type TaskType = TaskItem["type"];
export type TaskPriority = TaskItem["priority"];

/** A new task. The title is customer data: never logged, kept or put in a key. */
export interface NewTask {
  title: string;
  type: TaskType;
  priority: TaskPriority;
  dueAt: string;
  /** Someone else (needs `lead.assign`); undefined: the person adding it. */
  assignedUserId: string | undefined;
  /** A lead page links its lead; a customer page the customer alone. */
  link: { leadId: string } | { customerId: string };
}

/** After any task change: the task lists, every store's My day (a task shows on each), and the history when it gained a row. */
function useTaskRefresh() {
  const queryClient = useQueryClient();
  return (customerId: string | null | undefined, history: boolean) =>
    Promise.all([
      queryClient.invalidateQueries({ queryKey: crmKeys.taskLists() }),
      queryClient.invalidateQueries({ queryKey: crmKeys.myDays() }),
      ...(history && customerId != null ? [queryClient.invalidateQueries({ queryKey: crmKeys.timeline(customerId) })] : []),
    ]);
}

/** Adds a task (`createTask`, `lead.write`; another assignee needs `lead.assign`). Not kept after it finishes. */
export function useCreateTask() {
  const refresh = useTaskRefresh();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async (task: NewTask, { api }) => {
      const body = {
        title: task.title,
        type: task.type,
        priority: task.priority,
        dueAt: task.dueAt,
        ...(task.assignedUserId === undefined ? {} : { assignedUserId: task.assignedUserId }),
        ...task.link,
      };
      const { data, error, response } = await api.POST("/api/tasks", { body });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: async () => {
      await refresh(undefined, false);
    },
  });
}

export interface ChangeTask {
  task: Pick<TaskItem, "id" | "rowVersion" | "customerId">;
  /** Complete only: what came of it (customer data). */
  outcome?: string | undefined;
}

/** Completes a task (`completeTask`, If-Match from the row's version): it also writes "Task completed" into the history. */
export function useCompleteTask() {
  const refresh = useTaskRefresh();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async ({ task, outcome }: ChangeTask, { api }) => {
      const { error, response } = await api.POST("/api/tasks/{id}/complete", {
        params: { path: { id: task.id }, header: ifMatchFromRowVersion(task.rowVersion) },
        body: outcome === undefined ? {} : { outcome },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: async (_result, { task }) => {
      await refresh(task.customerId, true);
    },
  });
}

/** Cancels a task (`cancelTask`, If-Match from the row's version). */
export function useCancelTask() {
  const refresh = useTaskRefresh();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async ({ task }: ChangeTask, { api }) => {
      const { error, response } = await api.POST("/api/tasks/{id}/cancel", { params: { path: { id: task.id }, header: ifMatchFromRowVersion(task.rowVersion) } });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: async (_result, { task }) => {
      await refresh(task.customerId, false);
    },
  });
}
