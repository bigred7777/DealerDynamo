import { describe, expect, it } from "vitest";
import { createQueryClient } from "../../../api/queryClient";
import { AdminAreaStillMountedError, adminFence, adminKey, adminPrefix, isAdminPrefixMounted, isRunCurrent, noteRun, removeAdminQueries, retainAdminPrefix } from "./adminKeys";

const dealerA = { mode: "viewAs", tenantId: "00000000-0000-4000-8000-00000000d001", sessionId: "00000000-0000-4000-8000-0000000e0001" } as const;
const dealerB = { mode: "viewAs", tenantId: "00000000-0000-4000-8000-00000000d002", sessionId: "00000000-0000-4000-8000-0000000e0002" } as const;
const self = { mode: "dealer", tenantId: "00000000-0000-4000-8000-00000000d001", sessionId: null } as const;
const microtask = () => Promise.resolve();

describe("area query keys", () => {
  it("Keys_start_with_admin_mode_dealer_and_session", () => {
    expect(adminPrefix(dealerA)).toEqual(["admin", "viewAs", dealerA.tenantId, dealerA.sessionId]);
    expect(adminKey(self, "/api/admin/overview", {})).toEqual(["admin", "dealer", self.tenantId, "self", "/api/admin/overview", {}]);
  });

  it("A_release_followed_by_a_remount_in_the_same_turn_keeps_the_data", async () => {
    const queryClient = createQueryClient();
    const release = retainAdminPrefix(queryClient, adminPrefix(dealerA));
    queryClient.setQueryData(adminKey(dealerA, "x"), 1);
    release();
    const again = retainAdminPrefix(queryClient, adminPrefix(dealerA));
    await microtask();
    expect(queryClient.getQueryData(adminKey(dealerA, "x"))).toBe(1);
    again();
    expect(queryClient.getQueryData(adminKey(dealerA, "x"))).toBe(1);
    await microtask();
    expect(queryClient.getQueryData(adminKey(dealerA, "x"))).toBeUndefined();
    expect(isAdminPrefixMounted(queryClient, adminPrefix(dealerA))).toBe(false);
  });

  it("Mounting_a_prefix_removes_every_prefix_that_is_not_mounted_and_moves_its_fence", () => {
    const queryClient = createQueryClient();
    queryClient.setQueryData(adminKey(dealerA, "x"), 1);
    queryClient.setQueryData(["tenants", "list"], 2);
    const fenceA = adminFence(queryClient, adminPrefix(dealerA));
    const fenceB = adminFence(queryClient, adminPrefix(dealerB));
    const release = retainAdminPrefix(queryClient, adminPrefix(dealerB));
    queryClient.setQueryData(adminKey(dealerB, "y"), 3);
    expect(queryClient.getQueryData(adminKey(dealerA, "x"))).toBeUndefined();
    expect(queryClient.getQueryData(["tenants", "list"])).toBe(2);
    expect(adminFence(queryClient, adminPrefix(dealerA))).not.toBe(fenceA);
    expect(adminFence(queryClient, adminPrefix(dealerB))).toBe(fenceB);
    // A second mount of the same prefix removes nothing of its own.
    retainAdminPrefix(queryClient, adminPrefix(dealerB))();
    expect(queryClient.getQueryData(adminKey(dealerB, "y"))).toBe(3);
    release();
  });

  it("removeAdminQueries_removes_every_area_query_and_moves_every_fence", () => {
    const queryClient = createQueryClient();
    queryClient.setQueryData(adminKey(dealerA, "x"), 1);
    queryClient.setQueryData(adminKey(self, "y"), 2);
    const fence = adminFence(queryClient, adminPrefix(self));
    removeAdminQueries(queryClient);
    expect(queryClient.getQueryCache().findAll({ queryKey: ["admin"] })).toEqual([]);
    expect(adminFence(queryClient, adminPrefix(self))).not.toBe(fence);
  });

  it("removeAdminQueries_never_removes_a_mounted_area_and_throws_in_development", () => {
    const queryClient = createQueryClient();
    const release = retainAdminPrefix(queryClient, adminPrefix(dealerB));
    queryClient.setQueryData(adminKey(dealerB, "y"), 3);
    queryClient.setQueryData(adminKey(dealerA, "x"), 1);
    expect(() => {
      removeAdminQueries(queryClient);
    }).toThrow(AdminAreaStillMountedError);
    expect(queryClient.getQueryData(adminKey(dealerB, "y"))).toBe(3);
    expect(queryClient.getQueryData(adminKey(dealerA, "x"))).toBeUndefined();
    release();
  });

  it("A_run_is_current_only_for_the_same_area_with_nothing_removed_since", () => {
    const queryClient = createQueryClient();
    const releaseA = retainAdminPrefix(queryClient, adminPrefix(dealerA));
    const note = noteRun(queryClient, adminPrefix(dealerA));
    expect(isRunCurrent(queryClient, note, adminPrefix(dealerA))).toBe(true);
    // Another area on screen: not current, even though both counts are equal (both untouched so far).
    const releaseB = retainAdminPrefix(queryClient, adminPrefix(dealerB));
    expect(adminFence(queryClient, adminPrefix(dealerB))).toBe(note.fence);
    expect(isRunCurrent(queryClient, note, adminPrefix(dealerB))).toBe(false);
    releaseB();
    releaseA();
  });

  it("Counts_belong_to_one_query_client", () => {
    const first = createQueryClient();
    const second = createQueryClient();
    first.setQueryData(adminKey(dealerA, "x"), 1);
    retainAdminPrefix(first, adminPrefix(dealerB))();
    expect(adminFence(first, adminPrefix(dealerA))).toBe(1);
    expect(adminFence(second, adminPrefix(dealerA))).toBe(0);
  });
});
