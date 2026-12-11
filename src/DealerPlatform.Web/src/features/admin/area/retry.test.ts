import { describe, expect, it, vi } from "vitest";
import { ApiError } from "../../../api/problem";
import { adminQueryRetry, adminRetryFor } from "./useAdminQuery";

// The general policy is replaced by one that retries everything, so only the area's own explicit check can refuse a retry of a
// refusal that ends the session (today the general policy happens never to retry a 4xx; the area must not depend on that).
vi.mock("../../../api/queryClient", async (load) => ({ ...(await load<typeof import("../../../api/queryClient")>()), shouldRetryQuery: () => true }));

describe("the area's retry policy", () => {
  it.each(["impersonation-expired", "impersonation-ended", "tenant-closed", "impersonation-invalid"])(
    "Session_end_refusals_are_never_retried: %s",
    (code) => {
      expect(adminQueryRetry(0, new ApiError(403, "Refused", { reasonCode: code }))).toBe(false);
    },
  );

  it("Other_failures_follow_the_general_policy", () => {
    expect(adminQueryRetry(0, new ApiError(500, "Error"))).toBe(true);
  });

  it("View_as_mode_never_retries_dealer_mode_follows_the_area_policy", () => {
    expect(adminRetryFor("viewAs")).toBe(false);
    expect(adminRetryFor("dealer")).toBe(adminQueryRetry);
  });
});
