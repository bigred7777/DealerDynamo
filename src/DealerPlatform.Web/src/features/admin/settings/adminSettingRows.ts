import { buildSettingRows, formatValue, type SettingRow, type SettingView, type SourceKind, type Store } from "../../settings/settingRows";

/** What a row offers a dealer: Change (and, for a store's own value, using the group's value again), or a note saying why not. */
export type AdminRowOffer = { kind: "change"; canClear: boolean } | { kind: "note"; text: string; limitsLink?: boolean };

/** One setting as the dealer's page shows it. The staff row's `action` is not used here: `offer` is the dealer's. */
export interface AdminSettingRow extends SettingRow {
  offer: AdminRowOffer;
  /** The value in words, or "Set for each store" for a store-only setting at the group level. */
  valueText: string;
  /** Where the value comes from, in the dealer's words, or "" where that means nothing (a store-only setting at the group level). */
  sourceText: string;
  description: string;
}

export const dealerSetsThis = "DealerDynamo sets this.";
export const setForEachStore = "Set for each store";

/** "texting" or "email", for a channel switch; undefined for any other key. */
export function switchChannel(key: string): { channel: "Sms" | "Email"; words: string } | undefined {
  if (key === "sms.enabled") return { channel: "Sms", words: "texting" };
  if (key === "email.enabled") return { channel: "Email", words: "email" };
  return undefined;
}

/** Where a value comes from, in the dealer's words. */
export function dealerSourceWords(source: SourceKind): string {
  switch (source) {
    case "default":
      return "The default";
    case "group":
      return "Your group's value";
    case "store":
      return "This store's own value";
    case "clamped":
      return "Limited by your contract";
    default:
      return "Not known";
  }
}

function offerFor(row: SettingRow, rooftopId: string | null): AdminRowOffer {
  const { definition, view, source } = row;
  // The server's tier wins (buildSettingRows already applied it): an Operator or System setting is never the dealer's.
  if (definition.tier !== "Dealer") return { kind: "note", text: dealerSetsThis };
  if (definition.scope === "Rooftop" && rooftopId === null) return { kind: "note", text: "Choose a store above to see or change it." };
  if (definition.scope === "Tenant" && rooftopId !== null) return { kind: "note", text: "Set for your whole group. Choose Whole group above to change it." };
  if (source === "clamped") {
    const channel = switchChannel(row.key)?.words ?? "this";
    return { kind: "note", text: `Your contract does not include ${channel} at this store. DealerDynamo can add it.`, limitsLink: true };
  }
  if (definition.control.type === "readOnly") return { kind: "note", text: definition.dealerNote ?? "You cannot change this here." };
  if (!view.editable) return { kind: "note", text: "You cannot change this here." };
  return { kind: "change", canClear: rooftopId !== null && source === "store" };
}

/**
 * The dealer's rows at one level (`rooftopId` null for the whole group), in the server's order. Settings the app does not know are left
 * out (the coupling test keeps the catalog equal to the server's, so there are none). Each row says what the dealer can do with it:
 * Change; a note for a setting DealerDynamo sets, one set at the other level, one limited by the contract, or one chosen elsewhere.
 */
export function buildAdminRows(views: readonly SettingView[], rooftopId: string | null): AdminSettingRow[] {
  return buildSettingRows(views, rooftopId, false)
    .filter((row) => row.known)
    .map((row) => {
      const storeOnlyAtGroup = row.definition.scope === "Rooftop" && rooftopId === null;
      return {
        ...row,
        offer: offerFor(row, rooftopId),
        valueText: storeOnlyAtGroup ? setForEachStore : formatValue(row.definition, row.view.value),
        sourceText: storeOnlyAtGroup ? "" : dealerSourceWords(row.source),
        description: row.definition.dealerDescription ?? row.definition.description,
      };
    });
}

/** Whether a row's value, where it comes from and its version are those pinned when a panel opened. */
export function samePinned(view: SettingView, pinned: Pick<SettingView, "value" | "source" | "rowVersion">): boolean {
  return view.value === pinned.value && view.source === pinned.source && view.rowVersion === pinned.rowVersion;
}

/** "your whole group" or the store's name. */
export function dealerLevelWords(rooftopId: string | null, stores: readonly Store[]): string {
  return rooftopId === null ? "your whole group" : (stores.find((s) => s.id === rooftopId)?.name ?? "this store");
}
