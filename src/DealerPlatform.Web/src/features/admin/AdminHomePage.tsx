import { Link } from "react-router";
import { ApiError, NetworkError } from "../../api/problem";
import { ErrorState, Pill, Spinner } from "../../ui";
import { useAdminPage } from "./area/adminPage";
import { useAdminAreaPaths } from "./area/useAdminAreaPaths";
import { useAdminOverview } from "./area/useAdminOverview";
import styles from "./AdminHomePage.module.css";
import { accountModeText, channelName, liveText, overviewStatus } from "./overviewWords";

/** The overview could not be read: access wording for a refusal, else the error with "Try again". */
function OverviewFailed({ error, onRetry }: { error: unknown; onRetry: () => void }) {
  const refused = error instanceof ApiError && error.status === 403;
  if (refused) {
    return <ErrorState title="You do not have access to this right now" detail="If you think you should, ask the person who manages your account." />;
  }
  const detail = error instanceof ApiError || error instanceof NetworkError ? error.message : "Something went wrong. Try again.";
  const retry = !(error instanceof ApiError && error.status < 500);
  return <ErrorState title="Your overview could not be loaded" detail={detail} onRetry={retry ? onRetry : undefined} />;
}

/**
 * The area's overview (`/admin`, and `/view-as/:tenantId` for staff): the dealer's name, the account status in words with the trial
 * end day (read by its UTC date), and per channel who runs the provider account and whether it is live, each linking to its page
 * (Messaging providers, Onboarding progress). The shell renders the h1 ("Overview") and the title.
 */
export function AdminHomePage() {
  const { today } = useAdminPage();
  const areaPaths = useAdminAreaPaths();
  const overview = useAdminOverview();
  const data = overview.data;

  if (data === undefined) {
    if (overview.isError) {
      return <OverviewFailed error={overview.error} onRetry={() => void overview.refetch()} />;
    }
    return <Spinner label="Loading your overview" showLabel />;
  }

  const status = overviewStatus(data, today);
  const stores = data.rooftops.length;
  return (
    <>
      <section className={styles.card}>
        <h2 className={styles.name}>{data.name}</h2>
        <p className={styles.status}>
          <Pill tone={status.tone}>{status.text}</Pill>
          <span>{status.sentence}</span>
        </p>
      </section>
      {data.channels.length > 0 && (
        <section className={styles.card}>
          <h2 className={styles.heading}>Texting and email</h2>
          <ul className={styles.channels}>
            {data.channels.map((channel) => (
              <li key={channel.channel} className={styles.channel}>
                <h3 className={styles.channelName}>{channelName(channel.channel)}</h3>
                <dl className={styles.facts}>
                  <dt>Account</dt>
                  <dd>
                    <Link to={areaPaths.providers}>{accountModeText(channel.accountMode)}</Link>
                  </dd>
                  <dt>Status</dt>
                  <dd>
                    <Link to={areaPaths.onboarding}>{liveText(channel.live, stores)}</Link>
                  </dd>
                </dl>
              </li>
            ))}
          </ul>
        </section>
      )}
    </>
  );
}
