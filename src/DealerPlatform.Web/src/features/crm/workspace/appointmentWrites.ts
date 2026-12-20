import { useQueryClient } from "@tanstack/react-query";
import { ifMatchFromRowVersion } from "../../../api/etag";
import { toApiError } from "../../../api/problem";
import { useAppMutation } from "../../../api/useAppMutation";
import { crmKeys } from "../crmKeys";
import type { AppointmentItem } from "../crmTypes";

export type AppointmentType = AppointmentItem["type"];
export type AppointmentStatus = AppointmentItem["status"];

/** A new appointment at `storeId`. Notes are customer data: never logged, kept or put in a key. */
export interface NewAppointment {
  storeId: string;
  customerId: string;
  type: AppointmentType;
  scheduledStart: string;
  scheduledEnd: string;
  userId: string | undefined;
  notes: string | undefined;
  allowOverlap: boolean;
}

/** A reschedule: only what changed is sent (a missing key is left as it is; notes "" clears them). */
export interface MoveAppointment {
  appointment: Pick<AppointmentItem, "id" | "rowVersion" | "customerId">;
  changes: { scheduledStart?: string; scheduledEnd?: string; userId?: string; notes?: string };
  allowOverlap: boolean;
}

export interface ChangeAppointmentStatus {
  appointment: Pick<AppointmentItem, "id" | "rowVersion" | "customerId">;
  status: Exclude<AppointmentStatus, "Scheduled">;
}

/**
 * After any appointment change: the appointment lists, every store's My day, and the customer. A Sales booking and Showed move the
 * open opportunity's stage (`stage`): then every opportunity, lead and lead list read on screen too (the lead page shows the stage).
 * The push for the change arrives later and is coalesced (Task 9).
 */
function useAppointmentRefresh() {
  const queryClient = useQueryClient();
  return (customerId: string, stage: boolean) =>
    Promise.all([
      queryClient.invalidateQueries({ queryKey: crmKeys.appointmentLists() }),
      queryClient.invalidateQueries({ queryKey: crmKeys.myDays() }),
      queryClient.invalidateQueries({ queryKey: crmKeys.customer(customerId) }),
      ...(stage
        ? [
            queryClient.invalidateQueries({ queryKey: crmKeys.opportunityRecords() }),
            queryClient.invalidateQueries({ queryKey: crmKeys.leadRecords() }),
            queryClient.invalidateQueries({ queryKey: crmKeys.allLeadLists() }),
          ]
        : []),
    ]);
}

/** Books an appointment (`createAppointment`, `appointment.write` at the store; `allowOverlap` needs `lead.assign` there). */
export function useBookAppointment() {
  const refresh = useAppointmentRefresh();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async (book: NewAppointment, { api }) => {
      const body = {
        rooftopId: book.storeId,
        customerId: book.customerId,
        type: book.type,
        scheduledStart: book.scheduledStart,
        scheduledEnd: book.scheduledEnd,
        ...(book.userId === undefined ? {} : { userId: book.userId }),
        ...(book.notes === undefined ? {} : { notes: book.notes }),
        ...(book.allowOverlap ? { allowOverlap: true } : {}),
      };
      const { data, error, response } = await api.POST("/api/appointments", { body });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: async (_result, book) => {
      await refresh(book.customerId, book.type === "Sales");
    },
  });
}

/** Reschedules or edits an appointment (`updateAppointment`, If-Match from the row's version). */
export function useMoveAppointment() {
  const refresh = useAppointmentRefresh();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async ({ appointment, changes, allowOverlap }: MoveAppointment, { api }) => {
      const { error, response } = await api.PATCH("/api/appointments/{id}", {
        params: { path: { id: appointment.id }, header: ifMatchFromRowVersion(appointment.rowVersion) },
        body: { ...changes, ...(allowOverlap ? { allowOverlap: true } : {}) },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: async (_result, { appointment }) => {
      await refresh(appointment.customerId, false);
    },
  });
}

/** Confirms, cancels or marks an appointment (`changeAppointmentStatus`, If-Match from the row's version). */
export function useChangeAppointmentStatus() {
  const refresh = useAppointmentRefresh();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async ({ appointment, status }: ChangeAppointmentStatus, { api }) => {
      const { error, response } = await api.POST("/api/appointments/{id}/status", {
        params: { path: { id: appointment.id }, header: ifMatchFromRowVersion(appointment.rowVersion) },
        body: { status },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: async (_result, { appointment, status }) => {
      await refresh(appointment.customerId, status === "Showed");
    },
  });
}
