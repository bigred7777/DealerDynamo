import type { BoardVisit } from "../crmTypes";
import { crmWords } from "../crmWords";
import { showroomWords } from "./showroomWords";

/** The customer as a row and the End visit dialog name them. */
export function customerOf(visit: BoardVisit): string {
  return visit.customerName === null || visit.customerName.trim() === "" ? crmWords.myDay.customerWithNoName : visit.customerName;
}

/** The salesperson's name; undefined when the visit has none. */
export function salespersonOf(visit: BoardVisit): string | undefined {
  return visit.salespersonId === null ? undefined : (visit.salespersonName ?? showroomWords.visits.nameUnavailable);
}
