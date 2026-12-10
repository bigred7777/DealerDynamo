import { describe, expect, it } from "vitest";
import { inviteFailedState, readInviteFailed } from "./inviteState";

const tenant = "00000000-0000-4000-8000-00000000002a";
const other = "00000000-0000-4000-8000-00000000002b";
const admin = "00000000-0000-4000-8000-0000000000d1";

describe("invite failed state", () => {
  it("round-trips the flag and the two ids only", () => {
    expect(inviteFailedState(tenant, admin)).toEqual({ inviteFailed: true, tenantId: tenant, adminUserId: admin });
    expect(readInviteFailed(inviteFailedState(tenant, admin), tenant)).toBe(admin);
  });

  it("ignores state for another dealer and anything malformed", () => {
    expect(readInviteFailed(inviteFailedState(other, admin), tenant)).toBeUndefined();
    expect(readInviteFailed(null, tenant)).toBeUndefined();
    expect(readInviteFailed(undefined, tenant)).toBeUndefined();
    expect(readInviteFailed({ notice: "sessionEnded" }, tenant)).toBeUndefined();
    expect(readInviteFailed({ inviteFailed: false, tenantId: tenant, adminUserId: admin }, tenant)).toBeUndefined();
    expect(readInviteFailed({ inviteFailed: true, tenantId: tenant, adminUserId: "../x" }, tenant)).toBeUndefined();
    expect(readInviteFailed({ inviteFailed: true, adminUserId: admin }, tenant)).toBeUndefined();
    expect(readInviteFailed({ inviteFailed: true, tenantId: "not-an-id", adminUserId: admin }, "not-an-id")).toBeUndefined();
  });
});
