import { useMemo, useState, type ReactNode } from "react";
import { useCrmArea } from "../area/useCrmArea";
import { isKnownZone } from "../crmTime";
import type { CustomerRecord } from "../customers/customerQueries";
import { actingLeadOf, emptyDraft, WorkspaceContext, type ComposerDraft, type WorkspaceValue } from "./workspaceContext";

export interface WorkspaceProps {
  /** The customer as kept: Task 10's `CustomerRecord`, never the server's answer with its two sensitive members. */
  customer: CustomerRecord;
  /** The store acted for: the selected store on the customer page, the lead's store on the lead page (design 5.3). */
  actingStoreId: string;
  /** The lead page's lead; undefined on the customer page. */
  leadId?: string | undefined;
  /** Opens the page's Details tab (the composer's "Open Details"). */
  onShowDetails?: (() => void) | undefined;
  /** The page's tabs: History (Task 11), Tasks and appointments (Task 12), Details. */
  children: ReactNode;
}

/**
 * The customer workspace both record pages render around their tabs (design 5.3). It says which store the person acts for and which
 * lead a message or logged activity links (`useWorkspace`), what the person may do there, and keeps what they are writing to the
 * customer in memory while they move between tabs, a live re-read changes the page, or they choose another store.
 */
export function Workspace({ customer, actingStoreId, leadId, onShowDetails, children }: WorkspaceProps) {
  const { me, can, canAnywhere, viewerZone } = useCrmArea();
  const [draft, setDraft] = useState<ComposerDraft>(emptyDraft);
  // A template belongs to a store: a change of store keeps the words and drops the template.
  const [draftStore, setDraftStore] = useState(actingStoreId);
  if (draftStore !== actingStoreId) {
    setDraftStore(actingStoreId);
    setDraft((d) => ({ ...d, templateId: "" }));
  }

  const store = me.rooftops.find((s) => s.rooftopId.toLowerCase() === actingStoreId.toLowerCase());
  const value = useMemo<WorkspaceValue>(
    () => ({
      customer,
      actingStoreId,
      actingStoreName: store?.name ?? "",
      zone: store !== undefined && isKnownZone(store.timeZone) ? store.timeZone : viewerZone,
      actingLeadId: actingLeadOf(customer, actingStoreId, leadId),
      pageLeadId: leadId,
      canWrite: can("lead.write", actingStoreId),
      canLogForCustomer: canAnywhere("customer.write"),
      draft,
      setDraft,
      showDetails: onShowDetails,
    }),
    [customer, actingStoreId, store, viewerZone, leadId, can, canAnywhere, draft, onShowDetails],
  );
  return <WorkspaceContext.Provider value={value}>{children}</WorkspaceContext.Provider>;
}
