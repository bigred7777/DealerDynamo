import { ApiError, NetworkError, problemType } from "../../api/problem";
import { crmWords } from "./crmWords";

/**
 * What a CRM screen says when a request fails (design 7): the server stays the authority, so a control shown and then refused gets a
 * plain sentence, never a broken page. Never the server's own detail, and never anything about a customer.
 */
export function crmErrorMessage(error: unknown): string {
  if (error instanceof ApiError) {
    switch (error.status) {
      case 403:
        return crmWords.problems.forbidden;
      case 404:
        return crmWords.problems.notFound;
      case 412:
        // The app-wide wording for a stale change (src/api/problem.ts).
        return error.message;
      case 503:
        if (error.type === problemType("service-unavailable")) return crmWords.problems.busy;
        return error.message;
      default:
        return error.message;
    }
  }
  if (error instanceof NetworkError) return error.message;
  return crmWords.problems.unknown;
}

/** Whether the refusal may mean the person's stores or permissions changed since `/api/me` was read (403, or 404 for a store). */
export function mayBeAccessChange(error: unknown): boolean {
  return error instanceof ApiError && (error.status === 403 || error.status === 404);
}

/**
 * Whether a failed write leaves it unknown if the server did the work: no answer at all, or any answer of 500 or above (a gateway that
 * gave up waiting, or the API's own `server-error`, which can come after the work was committed), except the API's 503
 * `service-unavailable`, its one refusal made before doing anything. A 4xx (429 included) was refused before the work. Screens say
 * "We could not tell whether ..." and read the list again, so nothing is done twice by mistake.
 */
export function isUnclearOutcome(error: unknown): boolean {
  if (error instanceof NetworkError) return true;
  if (!(error instanceof ApiError) || error.status < 500) return false;
  return !(error.status === 503 && error.type === problemType("service-unavailable"));
}
