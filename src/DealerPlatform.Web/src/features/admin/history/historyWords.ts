import { settingDefinition } from "../../settings/settingCatalog";
import type { AdminReadData } from "../area/useAdminQuery";

export type HistoryEntry = AdminReadData<"/api/admin/history">[number];
type Store = AdminReadData<"/api/admin/overview">["rooftops"][number];

/**
 * One sentence per history entry, in the dealer's voice, built only from what the row carries (`GET /api/admin/history`: when, who,
 * what kind, the setting's key and the store; never a value, a reason or a staff member's name, because none are sent).
 * - The actor exactly as sent: "DealerDynamo staff", "DealerDynamo" (the platform itself) or a user's display name. Never "You": the row
 *   names a person by display name only, and in view-as mode the viewer is staff.
 * - A setting by its catalog name in quotes; a key the catalog lacks by the key; no key (the server could not read one) as "a setting".
 * - The store by its name from the overview; none: "your whole group"; a store not in the overview: "a store not on your list" (never its id).
 * - A contract limit's Update says only that its end changed (an end, a cancel, the old half of a replace and an extension all look alike).
 *   A connection's Update says only that it was updated (keys, status or the platform's own update all look alike).
 * - An action this page does not know, for a known kind, is named in brackets; an unknown kind by its code and action.
 */
export function historySentence(entry: HistoryEntry, stores: readonly Store[]): string {
  const { actor, action } = entry;
  const place = placeOf(entry.rooftopId, stores);
  const what: string = entry.what;
  switch (what) {
    case "Setting": {
      const setting = settingOf(entry.settingKey);
      if (action === "Insert") return `${actor} set ${setting} ${place}.`;
      if (action === "Update") return `${actor} changed ${setting} ${place}.`;
      if (action === "Delete") {
        // What the store follows afterwards (the group's value or the default) is not in the row, so it is not said.
        if (entry.rooftopId === null) return `${actor} cleared ${setting}.`;
        const known = stores.some((s) => s.rooftopId.toLowerCase() === entry.rooftopId?.toLowerCase());
        return `${actor} cleared ${storeValueOf(entry.rooftopId, stores)} for ${setting}${known ? "" : " (a store not on your list)"}.`;
      }
      return `${actor} made a change to ${setting} ${place} (${action}).`;
    }
    case "ContractLimit":
      if (action === "Insert") return `${actor} added a contract limit ${place}.`;
      if (action === "Update") return `${actor} changed when a contract limit ends ${place}.`;
      return `${actor} made a change to a contract limit ${place} (${action}).`;
    case "Connection":
      if (action === "Insert") return `${actor} set up a messaging connection ${place}.`;
      if (action === "Update") return `${actor} updated a messaging connection ${place}.`;
      return `${actor} made a change to a messaging connection ${place} (${action}).`;
    case "AccountStatus":
      if (action === "Ops:SetTenantStatus") return `${actor} changed your account status.`;
      return `${actor} made a change to your account status (${action}).`;
    case "StaffView":
      if (action === "Ops:ImpersonationStart") return `${actor} started viewing your administration area.`;
      if (action === "Ops:ImpersonationEnd") return `${actor} stopped viewing your administration area.`;
      return `${actor} made a change to a staff view (${action}).`;
    default:
      return `${actor} made a change (${what}, ${action}).`;
  }
}

function settingOf(key: string | null): string {
  if (key === null) return "a setting";
  return `the setting "${settingDefinition(key)?.name ?? key}"`;
}

/** "Example North Store's own value", or "a store's own value" for a store not in the overview (the caller says which). */
function storeValueOf(rooftopId: string, stores: readonly Store[]): string {
  const store = stores.find((s) => s.rooftopId.toLowerCase() === rooftopId.toLowerCase());
  return store === undefined ? "a store's own value" : `${store.name}'s own value`;
}

function placeOf(rooftopId: string | null, stores: readonly Store[]): string {
  if (rooftopId === null) return "for your whole group";
  const store = stores.find((s) => s.rooftopId.toLowerCase() === rooftopId.toLowerCase());
  return store === undefined ? "for a store not on your list" : `for ${store.name}`;
}
