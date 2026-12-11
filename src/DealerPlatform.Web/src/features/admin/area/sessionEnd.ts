import { ApiError } from "../../../api/problem";

/** The reason codes the server puts on a 403 when an impersonation session can no longer be used (Plan 7 Task 1). */
export const sessionEndReasons = ["impersonation-expired", "impersonation-ended", "tenant-closed", "impersonation-invalid"] as const;

export type SessionEndReason = (typeof sessionEndReasons)[number];

function isSessionEndReason(code: string): code is SessionEndReason {
  return (sessionEndReasons as readonly string[]).includes(code);
}

/**
 * The session end reason of an area request's refusal: a 403 whose `reasonCode` is one of `sessionEndReasons`; otherwise
 * undefined. A 409 `tenant-closed` (starting or renewing a session) is not a refused area request and is not one.
 */
export function sessionEndReasonOf(error: unknown): SessionEndReason | undefined {
  if (!(error instanceof ApiError) || error.status !== 403 || error.reasonCode === undefined) {
    return undefined;
  }
  return isSessionEndReason(error.reasonCode) ? error.reasonCode : undefined;
}
