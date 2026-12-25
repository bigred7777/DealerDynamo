import { ApiError } from "../../../api/problem";
import { crmErrorMessage } from "../crmProblems";
import { leadWords } from "./leadWords";

/**
 * What a lead's screen says when reading the lead again failed (after a refused change, or after Reload): the change was not saved, why the
 * read failed, and Reload again. Never that the outcome is unknown or that the lead was read. A lead that is gone leaves nothing to try.
 */
export function leadNotRead(error: unknown): { title: string; line?: string; stale?: true; final?: true } {
  if (error instanceof ApiError && error.status === 404) return { title: leadWords.gone, final: true };
  return { title: leadWords.notSaved, line: crmErrorMessage(error), stale: true };
}
