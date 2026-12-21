import { useQueryClient } from "@tanstack/react-query";
import { ifMatchFromRowVersion } from "../../../api/etag";
import { toApiError } from "../../../api/problem";
import { useAppMutation } from "../../../api/useAppMutation";
import { crmKeys } from "../crmKeys";
import type { TaskItem } from "../crmTypes";

export interface AssignTask {
  task: Pick<TaskItem, "id" | "rowVersion">;
  userId: string;
}

/**
 * Gives a task to someone else (`assignTask`, `lead.assign` at the task's store, If-Match from the row's version: 412 when someone
 * changed it first, 428 without a version). Afterwards the task lists and every store's My day are read again (the task leaves one
 * person's day and joins another's). Nothing is written to the customer's history, so it is not read. Not kept after it finishes.
 */
export function useAssignTask() {
  const queryClient = useQueryClient();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async ({ task, userId }: AssignTask, { api }) => {
      const { error, response } = await api.POST("/api/tasks/{id}/assign", {
        params: { path: { id: task.id }, header: ifMatchFromRowVersion(task.rowVersion) },
        body: { userId },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: async () => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: crmKeys.taskLists() }),
        queryClient.invalidateQueries({ queryKey: crmKeys.myDays() }),
      ]);
    },
  });
}
