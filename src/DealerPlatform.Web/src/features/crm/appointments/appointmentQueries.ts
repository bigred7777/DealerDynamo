import { useQuery } from "@tanstack/react-query";
import { readApi } from "../../../api/client";
import { toApiError } from "../../../api/problem";
import { crmKeys } from "../crmKeys";
import type { AppointmentListQuery } from "./appointmentListParams";

/**
 * One store day of a store's appointments (`listAppointments`), mine or everyone's, in start order. Under `crmKeys.appointments`, so
 * every appointment write and the appointment pushes read it again. The key holds the store, the day's bounds, the person and the page
 * only, never notes. The previous page stays shown only while another page of the same day and choice loads.
 */
export function useAppointmentList(query: AppointmentListQuery) {
  return useQuery({
    queryKey: crmKeys.appointments({ list: "day", ...query }),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/api/appointments", { params: { query }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    placeholderData: (previous, previousQuery) => {
      const key = previousQuery?.queryKey[2] as Partial<AppointmentListQuery> | undefined;
      return key !== undefined && key.rooftopId === query.rooftopId && key.from === query.from && key.userId === query.userId ? previous : undefined;
    },
  });
}
