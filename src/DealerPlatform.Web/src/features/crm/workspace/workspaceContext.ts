import { createContext, useContext } from "react";
import type { CustomerRecord } from "../customers/customerQueries";

export type Channel = "Sms" | "Email";

/**
 * What the person is writing to the customer, kept by the workspace in memory only (never in storage, the address or history state), so
 * it survives a tab switch, a live re-read and a change of store. `to` is the chosen point's record id per channel.
 */
export interface ComposerDraft {
  channel: Channel | undefined;
  to: Partial<Record<Channel, string>>;
  /** "" for "Write my own". */
  templateId: string;
  subject: string;
  body: string;
}

export const emptyDraft: ComposerDraft = { channel: undefined, to: {}, templateId: "", subject: "", body: "" };

/**
 * The customer workspace (design 5.3), shared by the customer page and the lead page: the customer as kept (`CustomerRecord`, without
 * the two sensitive members), the store acted for and its zone, the lead messages and logs link (`actingLeadId`), the lead a task links
 * (`pageLeadId`, set on a lead page only), and what the person may do there.
 */
export interface WorkspaceValue {
  customer: CustomerRecord;
  actingStoreId: string;
  actingStoreName: string;
  /** The acting store's zone (the viewer's when the store has none this browser knows): every time in the workspace is shown in it. */
  zone: string;
  /** The lead messages and logged activities link: the page's lead, else the customer's newest open lead at the acting store. */
  actingLeadId: string | undefined;
  /** The lead page's own lead; undefined on the customer page (a task added there links to the customer alone). */
  pageLeadId: string | undefined;
  /** `lead.write` at the acting store: write to the customer, log against the lead. */
  canWrite: boolean;
  /** `customer.write` at some store: log against the customer alone, record consent. */
  canLogForCustomer: boolean;
  draft: ComposerDraft;
  setDraft: (change: (draft: ComposerDraft) => ComposerDraft) => void;
  /** Opens the page's Details tab, where there is one. */
  showDetails: (() => void) | undefined;
}

export const WorkspaceContext = createContext<WorkspaceValue | undefined>(undefined);

/** The workspace around this component. Only inside `Workspace`. */
export function useWorkspace(): WorkspaceValue {
  const value = useContext(WorkspaceContext);
  if (value === undefined) throw new Error("useWorkspace is used outside a Workspace.");
  return value;
}

/** The lead a message or logged activity links: `pageLeadId`, else the customer's newest New or Working lead at `storeId`, else none. */
export function actingLeadOf(customer: Pick<CustomerRecord, "leads">, storeId: string, pageLeadId?: string): string | undefined {
  if (pageLeadId !== undefined) return pageLeadId;
  const open = customer.leads
    .filter((lead) => lead.rooftopId.toLowerCase() === storeId.toLowerCase() && (lead.status === "New" || lead.status === "Working"))
    .sort((a, b) => b.receivedAt.localeCompare(a.receivedAt));
  return open[0]?.id;
}
