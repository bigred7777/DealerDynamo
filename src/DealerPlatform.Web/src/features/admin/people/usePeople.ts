import type { QueryKey } from "@tanstack/react-query";
import type { AdminAreaContextValue } from "../area/AdminAreaContext";
import { adminKey } from "../area/adminKeys";
import { useAdminQuery } from "../area/useAdminQuery";

/**
 * The key prefix of the People list in `area` (the area's own key for `GET /api/admin/people`, without its parameters): what a People
 * write invalidates once it is done (user management Task 5). The options read has its own key and is not covered.
 */
export function peopleListKey(area: Pick<AdminAreaContextValue, "mode" | "tenantId" | "sessionId">): QueryKey {
  return adminKey(area, "/api/admin/people");
}

/**
 * The dealership's people. Dealer mode reads once per visit (nothing is kept after the page closes); view-as keeps the area's five
 * minutes, since each read there is an audited request. Never polled.
 */
export function usePeopleList(mode: AdminAreaContextValue["mode"], enabled = true) {
  return useAdminQuery("/api/admin/people", {}, { enabled, ...(mode === "dealer" ? { gcTime: 0 } : {}) });
}

/** The stores and the assignable roles (Group Admin left out: it is the Administrator switch). Read as the list is. */
export function usePeopleOptions(mode: AdminAreaContextValue["mode"]) {
  return useAdminQuery("/api/admin/people/options", {}, mode === "dealer" ? { gcTime: 0 } : {});
}
