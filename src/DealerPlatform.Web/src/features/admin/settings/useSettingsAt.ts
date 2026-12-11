import { useAdminQuery } from "../area/useAdminQuery";

/** The parameters of `GET /api/settings` at a level: none for the whole group, the store otherwise (the page and its panels share the key). */
export function levelParams(rooftopId: string | null): { query?: { rooftopId: string } } {
  return rooftopId === null ? {} : { query: { rooftopId } };
}

/** The dealer's settings at a level, through the area (`enabled` false until the level is known). */
export function useSettingsAt(rooftopId: string | null, enabled = true) {
  return useAdminQuery("/api/settings", levelParams(rooftopId), { enabled });
}
