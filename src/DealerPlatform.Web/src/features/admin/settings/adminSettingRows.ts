import { buildSettingRows, formatValue, type SettingRow, type SettingView, type SourceKind, type Store } from "../../settings/settingRows";

/**
 * What giving up a store's own value is called: "group" (use the group's value again), "default" (a store-only setting), "remove" (a
 * channel switch whose own value is hidden behind the contract), or null when there is nothing to give up here.
 */
export type ClearKind = "group" | "default" | "remove" | null;

/** What a row offers a dealer: Change, or a note saying why not; and whether a store's own value can be given up. */
export type AdminRowOffer = { kind: "change"; clear: ClearKind } | { kind: "note"; text: string; limitsLink?: boolean; clear: ClearKind };

/**
 * Whether each channel is in the contract at the level shown (`/api/admin/entitlements` with `channelIncluded`), or that this could not
 * be told yet: the channel switches at a store are decided from it, not from the row's source (a store's own "false" never reads clamped).
 */
export type ContractCheck = { state: "known"; included: (channel: "Sms" | "Email") => boolean } | { state: "loading" } | { state: "failed" };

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

function offerFor(row: SettingRow, rooftopId: string | null, contract: ContractCheck): AdminRowOffer {
  const { definition, view, source } = row;
  // The server's tier wins (buildSettingRows already applied it): an Operator or System setting is never the dealer's.
  if (definition.tier !== "Dealer") return { kind: "note", text: dealerSetsThis, clear: null };
  if (definition.scope === "Rooftop" && rooftopId === null) return { kind: "note", text: "Choose a store above to see or change it.", clear: null };
  if (definition.scope === "Tenant" && rooftopId !== null) return { kind: "note", text: "Set for your whole group. Choose Whole group above to change it.", clear: null };
  const sw = switchChannel(row.key);
  if (sw !== undefined && rooftopId !== null) {
    // A channel switch: never offered while the contract is unknown, and never when the contract leaves the channel out, whatever the source.
    if (contract.state === "loading") return { kind: "note", text: "Checking your contract.", clear: null };
    if (contract.state === "failed") return { kind: "note", text: "We could not check your contract just now.", clear: null };
    if (!contract.included(sw.channel)) {
      // The store's own value can still be given up; a clamped row whose store holds a value of its own (the server sends that row's
      // version) has a hidden value that can be removed.
      const clear: ClearKind = source === "store" ? "default" : source === "clamped" && view.rowVersion !== null ? "remove" : null;
      return { kind: "note", text: `Your contract does not include ${sw.words} at this store. DealerDynamo can add it.`, limitsLink: true, clear };
    }
  }
  if (source === "clamped") {
    const channel = sw?.words ?? "this";
    return { kind: "note", text: `Your contract does not include ${channel} at this store. DealerDynamo can add it.`, limitsLink: true, clear: null };
  }
  if (definition.control.type === "readOnly") return { kind: "note", text: definition.dealerNote ?? "You cannot change this here.", clear: null };
  if (!view.editable) return { kind: "note", text: "You cannot change this here.", clear: null };
  const clear: ClearKind = rooftopId !== null && source === "store" ? (definition.scope === "Rooftop" ? "default" : "group") : null;
  return { kind: "change", clear };
}

/**
 * The dealer's rows at one level (`rooftopId` null for the whole group), in the server's order. Settings the app does not know are left
 * out (the coupling test keeps the catalog equal to the server's, so there are none). Each row says what the dealer can do with it:
 * Change; a note for a setting DealerDynamo sets, one set at the other level, one limited by the contract (for the channel switches at a
 * store, from `contract`), or one chosen elsewhere.
 */
export function buildAdminRows(views: readonly SettingView[], rooftopId: string | null, contract: ContractCheck): AdminSettingRow[] {
  return buildSettingRows(views, rooftopId, false)
    .filter((row) => row.known)
    .map((row) => {
      const storeOnlyAtGroup = row.definition.scope === "Rooftop" && rooftopId === null;
      return {
        ...row,
        offer: offerFor(row, rooftopId, contract),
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
