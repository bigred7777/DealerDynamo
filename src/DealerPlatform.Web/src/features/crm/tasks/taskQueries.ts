import { useQueries, useQuery } from "@tanstack/react-query";
import { readApi } from "../../../api/client";
import { toApiError } from "../../../api/problem";
import { crmKeys } from "../crmKeys";
import type { AssignablePerson, TaskItem } from "../crmTypes";
import { leadQueryOptions, opportunityQueryOptions } from "../leads/leadQueries";
import { taskListQuery, type TaskFilters } from "./taskListParams";
import { actionsAt, actionsWithoutStore, type TaskActions, type TaskPerson } from "./taskRules";

const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/**
 * One page of the person's tasks (`listTasks`) for the filters, "today" being the selected store's day. Kept under `crmKeys.tasks`, so
 * every task write and the lead-assigned push read it again. The key holds the filters and the computed `dueBefore` only, never a
 * title. The previous page stays shown only while another page of the same filters loads.
 */
export function useTaskList(filters: TaskFilters, today: { from: string; to: string }) {
  const query = taskListQuery(filters, today);
  return useQuery({
    queryKey: crmKeys.tasks({ list: "page", ...query }),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/api/tasks", { params: { query }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    placeholderData: (previous, previousQuery) => {
      const key = previousQuery?.queryKey[2] as Partial<typeof query> | undefined;
      return key !== undefined && key.assignedTo === query.assignedTo && key.status === query.status && key.dueBefore === query.dueBefore ? previous : undefined;
    },
  });
}

/** What the page knows of a row: its actions and stores once known (no controls until then), or that they cannot be known. */
export interface RowRules {
  /** Undefined while the task's store is read, and when it cannot be (then nothing is offered). */
  actions: TaskActions | undefined;
  /** The task's stores (lead's, then opportunity's; none for a task on the customer alone), when read or not needed. */
  stores: string[] | undefined;
}

/**
 * The actions each row offers, following the server's rule at the task's own store (Task 15 ruling Q1). A task has no store of its
 * own; where the answer is the same at every store the task could be at, nothing is read. Otherwise its lead or opportunity is read
 * (one read per distinct record, shared with the lead page's cache) and nothing is offered until that answers; a record that cannot be
 * read offers nothing (the server would say 404).
 */
export function useRowRules(tasks: readonly TaskItem[], person: TaskPerson): (task: TaskItem) => RowRules {
  const undecided = tasks.filter((task) => actionsWithoutStore(task, person) === undefined);
  const leadIds = [...new Set(undecided.flatMap((t) => (t.leadId === null ? [] : [t.leadId.toLowerCase()])))];
  const opportunityIds = [...new Set(undecided.flatMap((t) => (t.opportunityId === null ? [] : [t.opportunityId.toLowerCase()])))];
  // A record's store never changes: these observers never read it again by themselves (Task 15 review m6; staleness is per observer,
  // so the lead page keeps its own freshness for the same query).
  const leads = useQueries({ queries: leadIds.map((id) => ({ ...leadQueryOptions(id), retry: false, staleTime: Infinity })) });
  const opportunities = useQueries({ queries: opportunityIds.map((id) => ({ ...opportunityQueryOptions(id), retry: false, staleTime: Infinity })) });
  const storeOf = (ids: string[], reads: typeof leads | typeof opportunities, id: string) => reads[ids.indexOf(id.toLowerCase())]?.data?.rooftopId;
  return (task) => {
    const known = actionsWithoutStore(task, person);
    const leadStore = task.leadId === null ? undefined : storeOf(leadIds, leads, task.leadId);
    const opportunityStore = task.opportunityId === null ? undefined : storeOf(opportunityIds, opportunities, task.opportunityId);
    const read = (task.leadId === null || leadStore !== undefined) && (task.opportunityId === null || opportunityStore !== undefined);
    const stores = read ? [...(leadStore === undefined ? [] : [leadStore]), ...(opportunityStore === undefined ? [] : [opportunityStore])] : undefined;
    if (known !== undefined) return { actions: known, stores: task.leadId === null && task.opportunityId === null ? [] : stores };
    return { actions: stores === undefined ? undefined : actionsAt(task, stores, person), stores };
  };
}

/** The stores of one task, read for the Reassign dialog when the list did not need them (someone else's lead task). */
export function useTaskStores(task: TaskItem, enabled: boolean): { stores: string[] | undefined; failed: boolean } {
  const lead = useQuery({ ...leadQueryOptions(task.leadId ?? ""), enabled: enabled && task.leadId !== null, retry: false, staleTime: Infinity });
  const opportunity = useQuery({
    ...opportunityQueryOptions(task.opportunityId ?? ""),
    enabled: enabled && task.opportunityId !== null,
    retry: false,
    staleTime: Infinity,
  });
  const failed = lead.isError || opportunity.isError;
  const leadDone = task.leadId === null || lead.data !== undefined;
  const opportunityDone = task.opportunityId === null || opportunity.data !== undefined;
  if (!leadDone || !opportunityDone) return { stores: undefined, failed };
  return { stores: [...(lead.data === undefined ? [] : [lead.data.rooftopId]), ...(opportunity.data === undefined ? [] : [opportunity.data.rooftopId])], failed };
}

/** People read at several stores (`listAssignablePeople` each, the 60-second cache Task 12 uses), joined or intersected. */
export interface PeopleRead {
  /** Undefined while any store's list is read, or when one failed. */
  people: AssignablePerson[] | undefined;
  failed: boolean;
  refetch: () => void;
}

/**
 * The people at `storeIds`: `mode` "any" lists everyone who can be given work at one of them (a task on the customer alone, or the
 * "Whose tasks" choice: anyone the server accepts), each once, by name; "every" only those at all of them (a task whose lead and
 * opportunity are at two stores: the server checks both).
 */
export function usePeopleAt(storeIds: readonly string[], mode: "any" | "every", enabled = true): PeopleRead {
  const reads = useQueries({
    queries: storeIds.map((storeId) => ({
      queryKey: crmKeys.people(storeId),
      enabled,
      staleTime: 60_000,
      queryFn: async ({ signal }: { signal: AbortSignal }) => {
        const { data, error, response } = await readApi.GET("/api/crm/assignable-people", { params: { query: { rooftopId: storeId } }, signal });
        if (data === undefined || !response.ok) throw toApiError(response, error);
        return data;
      },
    })),
  });
  const failed = reads.some((r) => r.isError);
  const refetch = () => {
    for (const r of reads) void r.refetch();
  };
  if (reads.length === 0 || failed || reads.some((r) => r.data === undefined)) return { people: reads.length === 0 ? [] : undefined, failed, refetch };
  const lists = reads.map((r) => r.data ?? []);
  const all: AssignablePerson[] = [];
  for (const list of lists) for (const person of list) if (!all.some((p) => same(p.userId, person.userId))) all.push(person);
  const kept = mode === "any" ? all : all.filter((person) => lists.every((list) => list.some((p) => same(p.userId, person.userId))));
  return { people: kept.sort((a, b) => a.displayName.localeCompare(b.displayName) || a.userId.localeCompare(b.userId)), failed, refetch };
}
