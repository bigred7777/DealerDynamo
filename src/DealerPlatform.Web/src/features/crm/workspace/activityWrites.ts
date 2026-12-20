import { useQueryClient } from "@tanstack/react-query";
import { toApiError } from "../../../api/problem";
import { useAppMutation } from "../../../api/useAppMutation";
import { crmKeys } from "../crmKeys";

export type LogKind = "Call" | "Note" | "Visit";

/** A logged call, note or visit. Customer data (outcome, notes): never logged, kept or put in a key. */
export interface LogActivity {
  kind: LogKind;
  customerId: string;
  /** The acting lead it goes on; undefined: the customer alone. */
  leadId: string | undefined;
  /** The store acted for (its lead lists show the first response). */
  storeId: string;
  direction: "Inbound" | "Outbound" | undefined;
  outcome: string | undefined;
  durationSeconds: number | undefined;
  body: string | undefined;
  /** When it happened (an instant); undefined: just now, by the server's clock. */
  occurredAt: string | undefined;
}

/**
 * Logs what happened with the customer (`logActivity`): on the acting lead (`lead.write` at its store), else on the customer alone
 * (`customer.write`). The finished mutation is not kept (`gcTime: 0`). On success: the history (the row appears at its own time), every
 * store's My day (a logged contact answers "waiting for a reply"), and the lead with its store's lead lists (an outbound call records
 * the lead's first response and changes its version).
 */
export function useLogActivity() {
  const queryClient = useQueryClient();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async (log: LogActivity, { api }) => {
      const body = {
        kind: log.kind,
        customerId: log.customerId,
        ...(log.leadId === undefined ? {} : { leadId: log.leadId }),
        ...(log.direction === undefined ? {} : { direction: log.direction }),
        ...(log.outcome === undefined ? {} : { outcome: log.outcome }),
        ...(log.durationSeconds === undefined ? {} : { durationSeconds: log.durationSeconds }),
        ...(log.body === undefined ? {} : { body: log.body }),
        ...(log.occurredAt === undefined ? {} : { occurredAt: log.occurredAt }),
      };
      const { data, error, response } = await api.POST("/api/activities", { body });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: async (_result, log) => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: crmKeys.timeline(log.customerId) }),
        queryClient.invalidateQueries({ queryKey: crmKeys.myDays() }),
        ...(log.leadId === undefined
          ? []
          : [queryClient.invalidateQueries({ queryKey: crmKeys.lead(log.leadId) }), queryClient.invalidateQueries({ queryKey: crmKeys.leadLists(log.storeId) })]),
      ]);
    },
  });
}
