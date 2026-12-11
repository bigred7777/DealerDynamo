import { useEffect, useState } from "react";
import { useLocation, useNavigate } from "react-router";
import { adminAccessLostText, adminAccessLostTitle, readAdminAccessLost } from "../../app/adminAccessNotice";
import { SignOutButton } from "../../app/guardViews";
import { useAuth } from "../../app/useAuth";
import { Banner } from "../../ui";
import { AuthLayout } from "../auth/AuthLayout";
import authStyles from "../auth/AuthLayout.module.css";

/**
 * `/welcome`: where a dealership user who is not their dealer's administrator lands until the dealer app exists. It shows only what
 * the role check already returned (their own email) and requests nothing else; in particular no staff (`/ops`) data and nothing of
 * the dealer area.
 *
 * When the area's guard sent the person here because their administrator right was removed during the visit (router state from
 * `adminAccessLostState`), it says so once in a banner; the state is then cleared, so a reload or Back does not say it again.
 */
export function DealerUserPlaceholderPage() {
  const { user } = useAuth();
  const location = useLocation();
  const navigate = useNavigate();
  // Read once: the state is cleared below.
  const [accessLost] = useState(() => readAdminAccessLost(location.state));
  const statePresent = readAdminAccessLost(location.state);
  useEffect(() => {
    if (statePresent) {
      void navigate({ pathname: location.pathname, search: location.search, hash: location.hash }, { replace: true, state: null });
    }
  }, [statePresent, location.pathname, location.search, location.hash, navigate]);

  return (
    <AuthLayout title="Your DealerDynamo workspace is being set up" describedBy={accessLost ? accessLostId : undefined}>
      {accessLost && (
        <div id={accessLostId}>
          {/* Read with the heading (its description), which takes focus on arrival: not a live region as well. */}
          <Banner tone="info" title={adminAccessLostTitle} live={false}>
            {adminAccessLostText}
          </Banner>
        </div>
      )}
      <p className={authStyles.text}>Your dealership&apos;s workspace is not ready to use yet. We will let you know when it is.</p>
      {user !== undefined && (
        <p className={authStyles.muted}>
          Signed in as <span>{user.email}</span>
        </p>
      )}
      <div className={authStyles.actions}>
        <SignOutButton />
      </div>
    </AuthLayout>
  );
}

const accessLostId = "admin-access-lost";
