/**
 * What the new-dealer page hands the dealer page through router state when the dealer was created but the invitation email failed:
 * a flag, the dealer's id (so the banner shows only on that dealer) and the administrator's user id (to send the invitation again).
 * Never the address or the name.
 */
export interface InviteFailedState {
  inviteFailed: true;
  tenantId: string;
  adminUserId: string;
}

export function inviteFailedState(tenantId: string, adminUserId: string): InviteFailedState {
  return { inviteFailed: true, tenantId, adminUserId };
}

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/**
 * The administrator's user id when `state` says the invitation failed for the dealer `tenantId`, else undefined. Both ids must be
 * UUIDs; anything malformed, or state for another dealer, is ignored.
 */
export function readInviteFailed(state: unknown, tenantId: string): string | undefined {
  if (typeof state !== "object" || state === null) return undefined;
  const value = state as Partial<Record<keyof InviteFailedState, unknown>>;
  const ok =
    value.inviteFailed === true &&
    typeof value.tenantId === "string" &&
    uuid.test(value.tenantId) &&
    value.tenantId.toLowerCase() === tenantId.toLowerCase() &&
    typeof value.adminUserId === "string" &&
    uuid.test(value.adminUserId);
  return ok ? (value.adminUserId as string) : undefined;
}
