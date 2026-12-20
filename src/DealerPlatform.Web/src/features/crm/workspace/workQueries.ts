import { useQuery } from "@tanstack/react-query";
import { readApi } from "../../../api/client";
import { ApiError, problemType, toApiError } from "../../../api/problem";
import { crmKeys } from "../crmKeys";
import type { AppointmentItem, TaskItem } from "../crmTypes";

/** The most rows one list read asks for (the server's limit). */
export const workPageSize = 100;
/** Past appointments are shown this many to a page, newest first. */
export const pastPageSize = 10;

/** Whose tasks a list is for: the lead on a lead page, else the customer. Ids only. */
export type TaskLink = { leadId: string; customerId?: undefined } | { customerId: string; leadId?: undefined };

/**
 * The tasks of a customer or a lead (`listTasks` without `assignedTo`: every task for the record the person may see; a salesperson sees
 * their own). `open`: Open tasks only, soonest due first; otherwise every status. Under `crmKeys.tasks`, so a write re-reads it.
 */
export function useLinkedTasks(link: TaskLink, open: boolean, enabled = true) {
  const filters = { ...(link.leadId === undefined ? { customerId: link.customerId.toLowerCase() } : { leadId: link.leadId.toLowerCase() }), status: open ? "Open" : "Any" };
  return useQuery({
    queryKey: crmKeys.tasks(filters),
    enabled,
    queryFn: async ({ signal }) => {
      const query = { ...(link.leadId === undefined ? { customerId: link.customerId } : { leadId: link.leadId }), ...(open ? { status: "Open" } : {}), pageSize: workPageSize };
      const { data, error, response } = await readApi.GET("/api/tasks", { params: { query }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
  });
}

/** A range of a customer's appointments (`from` inclusive, `to` exclusive, by start), one page, oldest first. */
export interface AppointmentRange {
  from?: string | undefined;
  to?: string | undefined;
  page: number;
  pageSize: number;
}

/** The customer's appointments at the person's stores in `range` (`listAppointments`); rows at other stores are simply absent. */
export function useCustomerAppointments(customerId: string, range: AppointmentRange, enabled = true) {
  const filters = { customerId: customerId.toLowerCase(), from: range.from ?? "", to: range.to ?? "", page: range.page, pageSize: range.pageSize };
  return useQuery({
    queryKey: crmKeys.appointments(filters),
    enabled,
    queryFn: async ({ signal }) => {
      const query = {
        customerId,
        ...(range.from === undefined ? {} : { from: range.from }),
        ...(range.to === undefined ? {} : { to: range.to }),
        page: range.page,
        pageSize: range.pageSize,
      };
      const { data, error, response } = await readApi.GET("/api/appointments", { params: { query }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
  });
}

/** One task as it is now (Reload after a refusal); undefined when it is no longer one the person may see (404). */
export async function readTask(id: string): Promise<TaskItem | undefined> {
  const { data, error, response } = await readApi.GET("/api/tasks/{id}", { params: { path: { id } } });
  if (response.status === 404) return undefined;
  if (data === undefined || !response.ok) throw toApiError(response, error);
  return data;
}

/** One appointment as it is now (Reload after a refusal); undefined when it is no longer one the person may see (404). */
export async function readAppointment(id: string): Promise<AppointmentItem | undefined> {
  const { data, error, response } = await readApi.GET("/api/appointments/{id}", { params: { path: { id } } });
  if (response.status === 404) return undefined;
  if (data === undefined || !response.ok) throw toApiError(response, error);
  return data;
}

/** Whether `error` is a 409 of problem type `slug`. */
export function isConflict(error: unknown, slug: string): boolean {
  return error instanceof ApiError && error.status === 409 && error.type === problemType(slug);
}

/**
 * The customer's appointments that started before `to`, newest first: at most the 100 most recent (`listAppointments` lists oldest
 * first, so past 100 the last pages are read instead). `total` is how many there are in all.
 */
export function usePastAppointments(customerId: string, to: string, enabled = true) {
  return useQuery({
    queryKey: crmKeys.appointments({ customerId: customerId.toLowerCase(), to, past: true }),
    enabled,
    queryFn: async ({ signal }): Promise<{ items: AppointmentItem[]; total: number }> => {
      const page = async (n: number) => {
        const { data, error, response } = await readApi.GET("/api/appointments", {
          params: { query: { customerId, to, page: n, pageSize: workPageSize } },
          signal,
        });
        if (data === undefined || !response.ok) throw toApiError(response, error);
        return data;
      };
      const first = await page(1);
      let items = first.items;
      if (first.total > workPageSize) {
        const last = Math.ceil(first.total / workPageSize);
        const [before, final] = await Promise.all([page(last - 1), page(last)]);
        items = [...before.items, ...final.items].slice(-workPageSize);
      }
      return { items: [...items].reverse(), total: first.total };
    },
  });
}
