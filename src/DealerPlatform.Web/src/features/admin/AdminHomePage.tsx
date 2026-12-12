import { Link } from "react-router";
import { systemNow } from "../../app/clock";
import { Pill, Spinner } from "../../ui";
import { channelIncludedAnywhere } from "../shared/contract";
import { useAdminArea } from "./area/AdminAreaContext";
import { useAdminPage } from "./area/adminPage";
import { useAdminAreaPaths } from "./area/useAdminAreaPaths";
import { useAdminOverview } from "./area/useAdminOverview";
import { useAdminQuery } from "./area/useAdminQuery";
import styles from "./AdminHomePage.module.css";
import { ReadFailed } from "./ReadFailed";
import { accountModeText, channelName, liveText, overviewStatus } from "./overviewWords";

/**
 * The area's overview (`/admin`, and `/view-as/:tenantId` for staff): the dealer's name, the account status in words with the trial
 * end day (read by its UTC date), and per channel who runs the provider account and whether it is live, each linking to its page
 * (Messaging providers, Onboarding progress). The shell renders the h1 ("Overview") and the title. A channel that is not in the contract
 * anywhere (the contract read as the Onboarding page reads it) says so, with no link to Onboarding; while the contract is being read or
 * could not be read, a channel that is not live claims neither.
 */
export function AdminHomePage({ now = systemNow }: AdminHomePageProps) {
  const { today } = useAdminPage();
  const area = useAdminArea();
  const areaPaths = useAdminAreaPaths();
  const overview = useAdminOverview();
  // Per visit in dealer mode, as the other pages that read the contract; view-as keeps the area's five minutes (each read is audited).
  const entitlements = useAdminQuery("/api/admin/entitlements", {}, area.mode === "dealer" ? { gcTime: 0 } : {});
  const data = overview.data;

  if (data === undefined) {
    if (overview.isError) {
      return <ReadFailed title="Your overview could not be loaded" error={overview.error} onRetry={() => void overview.refetch()} />;
    }
    return <Spinner label="Loading your overview" showLabel />;
  }

  const status = overviewStatus(data, today);
  const stores = data.rooftops.length;
  const storeIds = data.rooftops.map((r) => r.rooftopId);
  const contract: ChannelContract = (channel) =>
    entitlements.data !== undefined
      ? channelIncludedAnywhere(channel, entitlements.data, storeIds, now())
        ? "included"
        : "excluded"
      : entitlements.isError
        ? "failed"
        : "loading";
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
                    <ChannelStatus live={channel.live} stores={stores} contract={contract(channel.channel)} onboarding={areaPaths.onboarding} />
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

export interface AdminHomePageProps {
  /** The clock for which contract periods are in effect (tests pass a fixed one). */
  now?: () => Date;
}

type ContractState = "included" | "excluded" | "loading" | "failed";
type ChannelContract = (channel: "Sms" | "Email") => ContractState;

/** A channel not in the contract says so; while the contract is unknown, one that is not live claims neither; else live or not. */
function ChannelStatus({ live, stores, contract, onboarding }: { live: boolean; stores: number; contract: ContractState; onboarding: string }) {
  if (contract === "excluded") return <>Not in your contract</>;
  if (!live && contract === "loading") return <>Checking your contract.</>;
  if (!live && contract === "failed") return <>We could not check your contract just now.</>;
  return <Link to={onboarding}>{liveText(live, stores)}</Link>;
}
