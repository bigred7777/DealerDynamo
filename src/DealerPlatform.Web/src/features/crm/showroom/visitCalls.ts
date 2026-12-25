import { skipToken, useQuery, useQueryClient } from "@tanstack/react-query";
import { crmKeys } from "../crmKeys";

/** When this page told a visit's salesperson that the customer waits, by the area's clock (milliseconds). */
export interface VisitCall {
  /** The first time: the wait before a handover counts from here. */
  first: number;
  last: number;
  /** The last one was not sent, because somebody else had told them less than a minute before. */
  byAnother: boolean;
}

/**
 * The calls to `salespersonId` about the visit `visitId`. Kept beside the lists, in memory only and gone with the session, so that closing
 * the dialog to look for the salesperson does not start the wait again. Another salesperson on the visit has not been told yet.
 */
export function useVisitCall(visitId: string, salespersonId: string | null) {
  const queryClient = useQueryClient();
  const queryKey = crmKeys.visitCall(visitId, salespersonId ?? "");
  const { data } = useQuery<VisitCall>({ queryKey, queryFn: skipToken, staleTime: Infinity, gcTime: Infinity });
  const note = (at: number, byAnother: boolean) => {
    queryClient.setQueryData<VisitCall>(queryKey, (current) => ({ first: current?.first ?? at, last: at, byAnother }));
  };
  return { told: data, note };
}
