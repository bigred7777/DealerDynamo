import { useQuery } from "@tanstack/react-query";
import { readApi } from "../../api/client";
import { toApiError } from "../../api/problem";
import type { DealerPerson } from "./peopleAccessWords";

/**
 * The query key of one dealer's people (`listTenantPeople`). Under `["tenants"]`, so a status change (which invalidates that) reads
 * them again too.
 */
export const dealerPeopleKey = (tenantId: string) => ["tenants", "people", tenantId.toLowerCase()] as const;

/**
 * A dealer's people as staff see them (`GET /ops/tenants/{tenantId}/people`): every person, by name, each `{ userId, displayName, state,
 * isAdministrator, joined }`, never an address or a role. Fresh for 30 seconds; every staff people write reads it again.
 */
export function useDealerPeople(tenantId: string) {
  return useQuery({
    queryKey: dealerPeopleKey(tenantId),
    queryFn: async ({ signal }): Promise<DealerPerson[]> => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/people", { params: { path: { tenantId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    staleTime: 30_000,
  });
}
