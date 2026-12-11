import { useId, useState } from "react";
import { systemNow } from "../../../app/clock";
import { Button, ProgressBar, Spinner } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { useAdminArea } from "../area/AdminAreaContext";
import { useAdminOverview } from "../area/useAdminOverview";
import { useAdminQuery } from "../area/useAdminQuery";
import { ReadFailed } from "../ReadFailed";
import styles from "./UsagePage.module.css";
import { buildUsage, type ChannelUsage, type UnitUsage } from "./usageModel";

export interface UsagePageProps {
  /** The clock for which contract periods are in effect (tests pass a fixed one). */
  now?: () => Date;
}

function Channel({ usage }: { usage: ChannelUsage }) {
  const headingId = useId();
  return (
    // A group, not a landmark: every store has a "Texting" and an "Email".
    <div role="group" aria-labelledby={headingId} className={styles.channel}>
      <h3 id={headingId} className={styles.channelName}>
        {usage.name}
      </h3>
      <p className={styles.line}>{usage.count}</p>
      {usage.allowanceText !== undefined && <p className={styles.line}>{`Allowance: ${usage.allowanceText}`}</p>}
      {usage.kind === "allowance" && usage.allowance !== null && (
        <ProgressBar value={usage.units} max={usage.allowance} label={usage.barLabel} valueText={usage.barText} tone={usage.tone} />
      )}
      {usage.marks.map((mark) => (
        <p key={mark} className={styles.mark}>
          {mark}
        </p>
      ))}
      {usage.lines.map((line) => (
        <p key={line} className={styles.muted}>
          {line}
        </p>
      ))}
    </div>
  );
}

function Unit({ unit }: { unit: UnitUsage }) {
  const headingId = useId();
  return (
    <section className={styles.card} aria-labelledby={headingId}>
      <h2 id={headingId} className={styles.unitName}>
        {unit.name}
      </h2>
      {unit.channels.map((channel) => (
        <Channel key={channel.key} usage={channel} />
      ))}
    </section>
  );
}

/**
 * The dealer's usage this month (`/admin/usage`, and `/view-as/:tenantId/usage` for staff), read-only: per store (and messages not
 * tied to a store, when there are any), per channel, the count, the allowance or "No limit", a bar with the figures also in words, the
 * 80% and 100% marks with their day while the figures are at or past them, and what happens at the allowance (what stops, or that it is
 * a guide only with the dealer's own provider). A channel outside the contract says so. One read of the usage per visit in dealer mode
 * (view-as keeps the area's five minutes) and on "Refresh" (the usage only); the contract is read once per visit too. Never polled. The shell
 * renders the h1; headings start at h2; focus never moves.
 */
export function UsagePage({ now = systemNow }: UsagePageProps) {
  const area = useAdminArea();
  // Dealer mode: nothing kept after the page closes, so each visit reads. View-as: the hook's five minutes (each read is audited).
  const perVisit = area.mode === "dealer" ? { gcTime: 0 } : {};
  const overview = useAdminOverview();
  const usage = useAdminQuery("/api/admin/usage/stores", {}, perVisit);
  // The contract is shared with the other pages; read per visit too, so a revisit in dealer mode reads it again.
  const entitlements = useAdminQuery("/api/admin/entitlements", {}, perVisit);
  const [announcement, setAnnouncement] = useState("");

  const refresh = () => {
    setAnnouncement("");
    void usage.refetch().then((result) => {
      setAnnouncement(result.isSuccess ? "Refreshed" : "Your usage could not be refreshed");
    });
  };

  if (overview.data === undefined || usage.data === undefined) {
    const failed = overview.data === undefined && overview.isError ? overview : usage.data === undefined && usage.isError ? usage : undefined;
    if (failed !== undefined) return <ReadFailed title="Your usage could not be loaded" error={failed.error} onRetry={() => void failed.refetch()} />;
    return <Spinner label="Loading your usage" showLabel />;
  }
  if (entitlements.isPending) return <Spinner label="Loading your usage" showLabel />;

  const model = buildUsage(usage.data, overview.data.rooftops, entitlements.data, now());
  const refreshFailed = usage.isError && !usage.isFetching;
  const noStores = overview.data.rooftops.length === 0;

  return (
    <div className={styles.page}>
      <div className={styles.toolbar}>
        <Button variant="secondary" busy={usage.isFetching} onClick={refresh}>
          Refresh
        </Button>
        <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
          {announcement}
        </span>
      </div>
      {/* In a named group so every line of the page sits in a landmark or group with a name. */}
      <section className={styles.notes} aria-label="About these figures">
        {model.monthNote !== undefined && <p className={styles.line}>{model.monthNote}</p>}
        {refreshFailed && <p className={styles.line}>Your usage could not be refreshed. What you see is from the last read.</p>}
        {model.contractUnknown && <p className={styles.line}>We could not check your contract just now, so a channel may show no limit where it is not in your contract.</p>}
        {noStores && <p className={styles.line}>You have no stores yet, so there is no usage to show.</p>}
      </section>
      {model.units.map((unit) => (
        <Unit key={unit.key} unit={unit} />
      ))}
    </div>
  );
}
