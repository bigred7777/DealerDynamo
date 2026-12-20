import { useInfiniteQuery, useQuery, useQueryClient } from "@tanstack/react-query";
import { readApi } from "../../../api/client";
import { toApiError } from "../../../api/problem";
import { useAppMutation } from "../../../api/useAppMutation";
import { crmKeys } from "../crmKeys";
import type { SendingTemplate } from "../crmTypes";

/** How many history rows one read asks for (the server's default). */
export const historyPageSize = 50;

/**
 * The customer's history (`getCustomerTimeline`), newest first, read a page at a time with the server's `nextBefore` cursor. Under
 * `crmKeys.timeline(id)`, so a customer's reply pushed while it is open (Task 9) and the person's own send read it again, every loaded
 * page included.
 */
export function useTimeline(customerId: string) {
  return useInfiniteQuery({
    queryKey: crmKeys.timeline(customerId),
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam, signal }) => {
      const query = pageParam === undefined ? { take: historyPageSize } : { before: pageParam, take: historyPageSize };
      const { data, error, response } = await readApi.GET("/api/customers/{id}/timeline", { params: { path: { id: customerId }, query }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    getNextPageParam: (last) => last.nextBefore ?? undefined,
  });
}

/** The templates a person may send from `storeId` on `channel` (`listSendingTemplates`, `lead.write` there). Read only when `enabled`. */
export function useSendingTemplates(storeId: string, channel: "Sms" | "Email", enabled: boolean) {
  return useQuery({
    queryKey: crmKeys.templates(storeId, channel),
    queryFn: async ({ signal }): Promise<SendingTemplate[]> => {
      const { data, error, response } = await readApi.GET("/api/crm/sending-templates", { params: { query: { rooftopId: storeId, channel } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    enabled,
  });
}

export interface SendMessage {
  customerId: string;
  channel: "Sms" | "Email";
  /** The point as the server lists it. */
  contactPoint: string;
  storeId: string;
  leadId: string | undefined;
  templateId: string | undefined;
  body: string | undefined;
  subject: string | undefined;
}

/**
 * Writes to the customer (`sendCustomerMessage`, `lead.write` at the store). A refusal throws the `ApiError` (or `NetworkError`) for the
 * composer to word. The variables hold the message, so the finished mutation is not kept (`gcTime: 0`) and is never logged. On success
 * the history, the store's My day (a reply ends "waiting") and the lead (its first response) are read again.
 */
export function useSendMessage() {
  const queryClient = useQueryClient();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async (send: SendMessage, { api }) => {
      const body = {
        channel: send.channel,
        contactPoint: send.contactPoint,
        rooftopId: send.storeId,
        ...(send.leadId === undefined ? {} : { leadId: send.leadId }),
        ...(send.subject === undefined ? {} : { subject: send.subject }),
        ...(send.templateId === undefined ? { body: send.body ?? "" } : { templateId: send.templateId }),
      };
      const { data, error, response } = await api.POST("/api/customers/{id}/messages", { params: { path: { id: send.customerId } }, body });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: async (_result, send) => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: crmKeys.timeline(send.customerId) }),
        queryClient.invalidateQueries({ queryKey: crmKeys.myDay(send.storeId) }),
        ...(send.leadId === undefined ? [] : [queryClient.invalidateQueries({ queryKey: crmKeys.lead(send.leadId) })]),
      ]);
    },
  });
}
