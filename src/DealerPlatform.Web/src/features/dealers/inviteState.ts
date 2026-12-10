/**
 * What the new-dealer page hands the dealer page through router state when the dealer was created but the invitation email failed:
 * a flag and the administrator's user id (to send the invitation again). Never the address or the name.
 */
export interface InviteFailedState {
  inviteFailed: true;
  adminUserId: string;
}

export function inviteFailedState(adminUserId: string): InviteFailedState {
  return { inviteFailed: true, adminUserId };
}

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The administrator's user id when `state` says the invitation failed, else undefined (anything malformed is ignored). */
export function readInviteFailed(state: unknown): string | undefined {
  if (typeof state !== "object" || state === null) return undefined;
  const { inviteFailed, adminUserId } = state as Partial<Record<keyof InviteFailedState, unknown>>;
  return inviteFailed === true && typeof adminUserId === "string" && uuid.test(adminUserId) ? adminUserId : undefined;
}
