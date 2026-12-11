import { describe, expect, it } from "vitest";
import { markSessionEnded, markSessionStarted } from "../../api/queryClient";
import { forgetSession, forgetViewAsSessions, isRemembered, rememberSession, sessionFor } from "./sessionStore";
import { readViewAsEnded, viewAsEndedState } from "./viewAsEnded";
import { leftToast, possessive, timeLeftText } from "./viewAsWords";

const tenant = "00000000-0000-4000-8000-00000000D001";
const session = { tenantId: tenant, sessionId: "00000000-0000-4000-8000-0000000e0001", expiresAt: 1, capAt: 2, offsetMs: 0 };
const operator = "00000000-0000-4000-8000-000000000001";

describe("sessionStore", () => {
  it("Keeps_a_session_by_dealer_for_its_staff_member_only", () => {
    rememberSession(session, operator);
    expect(sessionFor(tenant.toLowerCase(), operator)).toEqual({ ...session, tenantId: tenant.toLowerCase() });
    expect(sessionFor(tenant, "00000000-0000-4000-8000-000000000002")).toBeUndefined();
    // Asking as someone else forgot it.
    expect(sessionFor(tenant, operator)).toBeUndefined();
  });

  it.each([
    ["a sign-out or expiry", markSessionEnded],
    ["a sign-in", markSessionStarted],
  ])("Forgets_a_session_of_an_earlier_staff_sign_in: %s", (_, change) => {
    rememberSession(session, operator);
    change();
    expect(sessionFor(tenant, operator)).toBeUndefined();
  });

  it("Forgets_one_or_every_session", () => {
    rememberSession(session, operator);
    forgetSession(tenant, "another");
    expect(isRemembered(tenant, session.sessionId)).toBe(true);
    forgetSession(tenant, session.sessionId);
    expect(isRemembered(tenant, session.sessionId)).toBe(false);
    rememberSession(session, operator);
    forgetViewAsSessions();
    expect(isRemembered(tenant, session.sessionId)).toBe(false);
  });
});

describe("router state and words", () => {
  it("Reads_only_the_four_reason_codes_from_router_state", () => {
    expect(readViewAsEnded(viewAsEndedState("impersonation-ended"))).toBe("impersonation-ended");
    expect(readViewAsEnded({ viewAsEnded: "forbidden" })).toBeUndefined();
    expect(readViewAsEnded({ viewAsEnded: { sessionId: "x" } })).toBeUndefined();
    expect(readViewAsEnded(null)).toBeUndefined();
    expect(Object.keys(viewAsEndedState("tenant-closed"))).toEqual(["viewAsEnded"]);
  });

  it("Words_the_time_left_and_names", () => {
    expect(possessive("Harbor Motors")).toBe("Harbor Motors'");
    expect(possessive("Example Dealer")).toBe("Example Dealer's");
    expect(possessive("HARBOR MOTORS")).toBe("HARBOR MOTORS'");
    const end = Date.parse("2026-12-10T15:20:00Z");
    expect(timeLeftText(60_000, end)).toBe("1 minute left, until 10 Dec 2026, 10:20 AM EST.");
    expect(timeLeftText(59_999, end)).toBe("Less than a minute left, until 10 Dec 2026, 10:20 AM EST.");
    expect(timeLeftText(19 * 60_000 + 1, end)).toBe("20 minutes left, until 10 Dec 2026, 10:20 AM EST.");
  });

  it("Words_the_toast_after_leaving", () => {
    expect(leftToast("Harbor Motors", 20 * 60_000)).toBe(
      "You left the view of Harbor Motors. It stays open for 20 more minutes: choose View as dealer admin on the dealer's page to carry on.",
    );
    expect(leftToast("Harbor Motors", 60_000)).toContain("It stays open for 1 more minute:");
    expect(leftToast("Harbor Motors", 30_000)).toContain("It stays open for less than a minute:");
    expect(leftToast("Harbor Motors", 0)).toBe("You left the view of Harbor Motors. Its time has run out.");
  });
});
