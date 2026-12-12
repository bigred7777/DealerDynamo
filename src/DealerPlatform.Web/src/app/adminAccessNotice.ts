/**
 * What the dealer area's guard hands the dealership user's start page (the chat area) through router state when the person it had let
 * into the area is no longer their dealer's administrator: one flag, nothing else. The chat area shows the sentence once and clears it.
 */
export interface AdminAccessLostState {
  adminAccessLost: true;
}

export const adminAccessLostState: AdminAccessLostState = { adminAccessLost: true };

/** Whether `state` (router state, of any shape) says the administrator right was lost. Anything else is ignored. */
export function readAdminAccessLost(state: unknown): boolean {
  return typeof state === "object" && state !== null && (state as Partial<Record<keyof AdminAccessLostState, unknown>>).adminAccessLost === true;
}

/** The sentence, shown in the area when it happens and in the chat area afterwards. */
export const adminAccessLostTitle = "You no longer have access to the administration area";
export const adminAccessLostText =
  "Your administrator rights were changed. If you need them back, ask the person who manages your DealerDynamo account.";
