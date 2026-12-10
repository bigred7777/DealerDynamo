import { SignOutButton } from "../../app/guardViews";
import { useAuth } from "../../app/useAuth";
import { AuthLayout } from "../auth/AuthLayout";
import authStyles from "../auth/AuthLayout.module.css";

/**
 * `/welcome`: where a dealership user lands until the dealer app exists. It shows only what the role check already returned (their
 * own email) and requests nothing else; in particular no staff (`/ops`) data.
 */
export function DealerUserPlaceholderPage() {
  const { user } = useAuth();
  return (
    <AuthLayout title="Your DealerDynamo workspace is being set up">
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
