import { useQueryClient } from "@tanstack/react-query";
import type { components } from "../../../api/schema";
import { ifMatchFromRowVersion } from "../../../api/etag";
import { isStaleWrite, toApiError } from "../../../api/problem";
import { useAppMutation, type AppMutationContext } from "../../../api/useAppMutation";
import { crmKeys } from "../crmKeys";
import type { LeadDetail, OpportunityDetail } from "../crmTypes";
import { isUnclearOutcome } from "../crmProblems";
import { isOpenStage, type LeadStatus, type OpportunityStage } from "./leadTransitions";
import type { CreateLeadRequest } from "./newLeadForm";

/** The lead as a change needs it: its id, the version it was read at (If-Match), and where it lives. */
export type LeadRef = Pick<LeadDetail, "id" | "rowVersion" | "rooftopId" | "customerId">;

/**
 * After a change to the lead: the lead, its customer (rows and opportunities), every opportunity read (an assignment moves the open
 * opportunity to the new salesperson, so its version moves: final review B Minor 1), the history (a note), tasks, My day and lead lists.
 */
function useLeadRefresh() {
  const queryClient = useQueryClient();
  return (lead: LeadRef) =>
    Promise.all([
      queryClient.invalidateQueries({ queryKey: crmKeys.lead(lead.id) }),
      queryClient.invalidateQueries({ queryKey: crmKeys.opportunityRecords() }),
      queryClient.invalidateQueries({ queryKey: crmKeys.customer(lead.customerId) }),
      queryClient.invalidateQueries({ queryKey: crmKeys.timeline(lead.customerId) }),
      queryClient.invalidateQueries({ queryKey: crmKeys.taskLists() }),
      queryClient.invalidateQueries({ queryKey: crmKeys.myDays() }),
      queryClient.invalidateQueries({ queryKey: crmKeys.leadLists(lead.rooftopId) }),
    ]);
}

/** Members of a lead that the sending job's first-response stamp changes, and nothing else does on its own. */
const stampMembers: ReadonlySet<string> = new Set<keyof LeadDetail>(["firstResponseAt", "rowVersion"]);

/**
 * Whether `now` differs from `seen` only by the first-response stamp and the row version: everything the person can see or was acting
 * on (status and closed state, salesperson, BDC agent, store, and every other member) is as it was when the write was made.
 */
export function onlyStampMoved(seen: LeadDetail, now: LeadDetail): boolean {
  const members = new Set([...Object.keys(seen), ...Object.keys(now)]);
  for (const member of members) {
    if (stampMembers.has(member)) continue;
    if ((seen as Record<string, unknown>)[member] !== (now as Record<string, unknown>)[member]) return false;
  }
  return true;
}

/**
 * Sends a lead write with the version of `seen`, the copy it was made from. The sending job stamps a lead's first response with no push
 * (final review B-I1), which moves its version: when that write is refused 412, the lead is read once, and when nothing but the stamp
 * and the version moved, the same write is sent ONCE more with the new version, saying nothing. In every other case (a colleague's
 * change, a read that fails) the first refusal is thrown, so the page says "someone else changed this" as before. The resend's own
 * failure (412, unclear, any other) is thrown as it is. It stays guarded by If-Match, so nothing anyone saved since is overwritten.
 */
async function withStampResend<T>(api: AppMutationContext["api"], seen: LeadDetail, write: (rowVersion: string) => Promise<T>): Promise<T> {
  try {
    return await write(seen.rowVersion);
  } catch (failure) {
    if (!isStaleWrite(failure)) throw failure;
    let now: LeadDetail | undefined;
    try {
      const read = await api.GET("/api/leads/{id}", { params: { path: { id: seen.id } } });
      now = read.response.ok ? read.data : undefined;
    } catch {
      now = undefined;
    }
    if (now === undefined || !onlyStampMoved(seen, now)) throw failure;
    return write(now.rowVersion);
  }
}

export interface ChangeLeadStatus {
  /** The lead as the person saw it when they acted: its version is sent (If-Match), and the rest decides a resend (B-I1). */
  lead: LeadDetail;
  status: Extract<LeadStatus, "Working" | "Converted">;
}

/** Marks a lead Working or Converted (`changeLeadStatus`, `lead.write` at its store, If-Match). Bad and Lost go through `useCloseLead`. */
export function useChangeLeadStatus() {
  const refresh = useLeadRefresh();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async ({ lead, status }: ChangeLeadStatus, { api }) => {
      await withStampResend(api, lead, async (rowVersion) => {
        const { error, response } = await api.POST("/api/leads/{id}/status", {
          params: { path: { id: lead.id }, header: ifMatchFromRowVersion(rowVersion) },
          body: { status },
        });
        if (!response.ok) throw toApiError(response, error);
      });
    },
    onSuccess: async (_result, { lead }) => {
      await refresh(lead);
    },
  });
}

export interface AssignLead {
  /** The lead as the dialog holds it (opened, or as a Reload read it): its version is sent, and the rest decides a resend (B-I1). */
  lead: LeadDetail;
  userId: string;
  /** Always sent: the server sets the BDC agent to what is sent, so leaving it out would remove them. */
  bdcUserId: string | null;
}

/** Assigns a lead (`assignLead`, `lead.assign` at its store, If-Match). The open opportunity and open tasks may follow (the answer says). */
export function useAssignLead() {
  const refresh = useLeadRefresh();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async ({ lead, userId, bdcUserId }: AssignLead, { api }) =>
      withStampResend(api, lead, async (rowVersion) => {
        const { data, error, response } = await api.POST("/api/leads/{id}/assign", {
          params: { path: { id: lead.id }, header: ifMatchFromRowVersion(rowVersion) },
          body: { userId, bdcUserId },
        });
        if (data === undefined || !response.ok) throw toApiError(response, error);
        return data;
      }),
    onSuccess: async (_result, { lead }) => {
      await refresh(lead);
    },
  });
}

export interface MoveStage {
  opportunity: Pick<OpportunityDetail, "id" | "rowVersion" | "customerId">;
  stage: OpportunityStage;
}

/** Moves the opportunity forward (`changeOpportunityStage`, `lead.write` at its store, If-Match from its own read). */
export function useMoveStage() {
  const queryClient = useQueryClient();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async ({ opportunity, stage }: MoveStage, { api }) => {
      const { error, response } = await api.POST("/api/opportunities/{id}/stage", {
        params: { path: { id: opportunity.id }, header: ifMatchFromRowVersion(opportunity.rowVersion) },
        body: { stage },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: async (_result, { opportunity }) => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: crmKeys.opportunity(opportunity.id) }),
        queryClient.invalidateQueries({ queryKey: crmKeys.customer(opportunity.customerId) }),
      ]);
    },
  });
}

/** What became of the lead's opportunity when the lead was closed. */
export type OpportunityOutcome = "closed" | "none" | "already-closed" | "sold" | "failed" | "unclear";

/**
 * Reads the opportunity now and marks it Lost with `reason`, with the version just read: the person asked for it to close with the
 * lead, so a stage another write moved it to in the meantime is not a reason to stop. Already Sold or Lost: nothing is sent ("sold"
 * says a deal was booked meanwhile, Task 13 review m6).
 */
async function closeOpportunity(
  api: AppMutationContext["api"],
  opportunityId: string,
  reason: string,
): Promise<"closed" | "already-closed" | "sold"> {
  const read = await api.GET("/api/opportunities/{id}", { params: { path: { id: opportunityId } } });
  if (read.data === undefined || !read.response.ok) throw toApiError(read.response, read.error);
  if (read.data.stage === "Sold") return "sold";
  if (!isOpenStage(read.data.stage)) return "already-closed";
  const { error, response } = await api.POST("/api/opportunities/{id}/stage", {
    params: { path: { id: opportunityId }, header: ifMatchFromRowVersion(read.data.rowVersion) },
    body: { stage: "Lost", lostReason: reason },
  });
  if (!response.ok) throw toApiError(response, error);
  return "closed";
}

export interface CloseLead {
  /** The lead as the dialog holds it (opened, or as a Reload read it): its version is sent, and the rest decides a resend (B-I1). */
  lead: LeadDetail;
  status: Extract<LeadStatus, "Lost" | "Bad">;
  /** Customer data: sent in the two bodies only, never logged, kept or put in a key. */
  reason: string;
  /** The lead's open opportunity, when it has one. */
  opportunityId: string | undefined;
}

/**
 * Closes a lead (design 5.2 screen 3, ruling Q3): its status to Lost or Bad with the reason (If-Match: the version of the copy the dialog
 * holds, the one it opened with or a Reload read; sent once more with a newer version only when nothing but the first-response stamp
 * moved, see `withStampResend`), then, when that worked, its open opportunity to Lost with the same reason (read again first, for its version). A failure of the
 * lead's change is thrown; the opportunity's outcome is returned, so a half-done close is said (the page also works it out from the data).
 * The two are not one change on the server.
 */
export function useCloseLead() {
  const refresh = useLeadRefresh();
  const queryClient = useQueryClient();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async ({ lead, status, reason, opportunityId }: CloseLead, { api }): Promise<OpportunityOutcome> => {
      await withStampResend(api, lead, async (rowVersion) => {
        const { error, response } = await api.POST("/api/leads/{id}/status", {
          params: { path: { id: lead.id }, header: ifMatchFromRowVersion(rowVersion) },
          body: { status, reason },
        });
        if (!response.ok) throw toApiError(response, error);
      });
      if (opportunityId === undefined) return "none";
      try {
        return await closeOpportunity(api, opportunityId, reason);
      } catch (failure) {
        return isUnclearOutcome(failure) ? "unclear" : "failed";
      }
    },
    onSuccess: async (_result, { lead, opportunityId }) => {
      await Promise.all([
        refresh(lead),
        ...(opportunityId === undefined ? [] : [queryClient.invalidateQueries({ queryKey: crmKeys.opportunity(opportunityId) })]),
      ]);
    },
  });
}

export interface CloseOpportunity {
  lead: LeadRef;
  opportunityId: string;
  reason: string;
}

/** "Close the opportunity": the second half of a close that did not finish, on its own (the lead is not changed again). */
export function useCloseOpportunity() {
  const queryClient = useQueryClient();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async ({ opportunityId, reason }: CloseOpportunity, { api }) => closeOpportunity(api, opportunityId, reason),
    onSettled: async (_result, _error, { lead, opportunityId }) => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: crmKeys.opportunity(opportunityId) }),
        queryClient.invalidateQueries({ queryKey: crmKeys.customer(lead.customerId) }),
        queryClient.invalidateQueries({ queryKey: crmKeys.myDays() }),
      ]);
    },
  });
}

/** What `createLead` answered: the lead's id and whether it was created or marked a duplicate of an open lead. */
export type CreatedLead = components["schemas"]["LeadManualLeadResponse"];

/**
 * Creates a hand-entered lead (`createLead`, `lead.write` at the body's store). The server has no idempotency key: a second save of
 * the same lead makes another one, so the page sends one save at a time and treats an unclear answer as "we could not tell". The
 * variables hold customer data, so a finished mutation is not kept (`gcTime: 0`). After it: every store's lead lists, My day, the
 * customer lists (a customer may be new) and the sources (a new name adds one).
 */
export function useCreateLead() {
  const queryClient = useQueryClient();
  return useAppMutation({
    gcTime: 0,
    mutationFn: async (body: CreateLeadRequest, { api }): Promise<CreatedLead> => {
      const { data, error, response } = await api.POST("/api/leads", { body });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSettled: async () => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: crmKeys.allLeadLists() }),
        queryClient.invalidateQueries({ queryKey: crmKeys.myDays() }),
        queryClient.invalidateQueries({ queryKey: crmKeys.customerLists() }),
        queryClient.invalidateQueries({ queryKey: crmKeys.sources() }),
      ]);
    },
  });
}
