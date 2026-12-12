import { useQuery } from "@tanstack/react-query";
import { readApi } from "../../../api/client";
import { toApiError } from "../../../api/problem";
import type { components } from "../../../api/schema";
import { chatKeys } from "../chatQueries";

export type StaffInbox = components["schemas"]["OpsChatInbox"];
export type StaffInboxRow = components["schemas"]["OpsChatInboxRow"];

/**
 * The staff inbox (`GET /ops/chat/inbox`): every dealership with a support conversation, already in the server's order (waiting first,
 * longest wait first, then the rest newest first), and the number waiting. One query for the menu count, the inbox page and a
 * conversation page's "Waiting since": a `support` nudge (`useChatCountsLive`), a reconnect, a reply and focus read it again.
 */
export function useStaffInbox() {
  return useQuery({
    queryKey: chatKeys.staffInbox,
    queryFn: async ({ signal }): Promise<StaffInbox> => {
      const { data, error, response } = await readApi.GET("/ops/chat/inbox", { signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    staleTime: 15_000,
    refetchOnWindowFocus: true,
  });
}
