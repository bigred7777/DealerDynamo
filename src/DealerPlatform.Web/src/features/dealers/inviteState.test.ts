import { describe, expect, it } from "vitest";
import { inviteFailedState, readInviteFailed } from "./inviteState";

const id = "00000000-0000-4000-8000-0000000000d1";

describe("invite failed state", () => {
  it("round-trips the flag and the id only", () => {
    expect(inviteFailedState(id)).toEqual({ inviteFailed: true, adminUserId: id });
    expect(readInviteFailed(inviteFailedState(id))).toBe(id);
  });

  it("ignores anything else", () => {
    expect(readInviteFailed(null)).toBeUndefined();
    expect(readInviteFailed(undefined)).toBeUndefined();
    expect(readInviteFailed({ notice: "sessionEnded" })).toBeUndefined();
    expect(readInviteFailed({ inviteFailed: false, adminUserId: id })).toBeUndefined();
    expect(readInviteFailed({ inviteFailed: true, adminUserId: "../x" })).toBeUndefined();
  });
});
