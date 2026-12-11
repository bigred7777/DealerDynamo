import type { UseQueryResult } from "@tanstack/react-query";
import { useAdminQuery, type AdminReadData } from "./useAdminQuery";

export type AdminOverview = AdminReadData<"/api/admin/overview">;

/** The dealer's name, account status, trial end, channels and stores (`adminGetOverview`), for the area's shell and pages. */
export function useAdminOverview(): UseQueryResult<AdminOverview> {
  return useAdminQuery("/api/admin/overview", {});
}
