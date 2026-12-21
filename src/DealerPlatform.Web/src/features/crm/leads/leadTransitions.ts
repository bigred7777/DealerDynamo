import type { LeadDetail, OpportunityDetail } from "../crmTypes";

export type LeadStatus = LeadDetail["status"];
export type OpportunityStage = OpportunityDetail["stage"];

/**
 * The status moves a person may make on a lead, as the server allows them (`LeadService`): New to Working, Bad or Lost; Working to
 * Converted, Bad or Lost; Duplicate to Working; nothing from Converted, Bad or Lost (there is no reopening a lead).
 */
export function leadTransitions(status: LeadStatus): LeadStatus[] {
  switch (status) {
    case "New":
      return ["Working", "Bad", "Lost"];
    case "Working":
      return ["Converted", "Bad", "Lost"];
    case "Duplicate":
      return ["Working"];
    default:
      return [];
  }
}

/** The open stages, in the server's order. */
const openStages: readonly OpportunityStage[] = ["New", "Contacted", "AppointmentSet", "Showed", "Demo", "WriteUp"];

/** Whether an opportunity at `stage` is still open (not Sold or Lost). */
export function isOpenStage(stage: OpportunityStage): boolean {
  return openStages.includes(stage);
}

/**
 * The stages an opportunity may move forward to (`OpportunityService.IsForward`): every later open stage, skipping allowed; never Sold
 * (booking a deal sets it) or Lost (closing the lead does). None from Write-up, Sold or Lost.
 */
export function forwardStages(stage: OpportunityStage): OpportunityStage[] {
  const at = openStages.indexOf(stage);
  return at < 0 ? [] : openStages.slice(at + 1);
}

/** The lead statuses a person may still assign from (the server allows any; a closed lead keeps its owner here). */
export function canAssignFrom(status: LeadStatus): boolean {
  return status === "New" || status === "Working" || status === "Duplicate";
}
