import { useId, useState } from "react";
import { systemNow } from "../../../app/clock";
import { formatInstant } from "../../../app/dates";
import { ApiError, NetworkError } from "../../../api/problem";
import { Button, ErrorState, Pill, Spinner, type Tone } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { useAdminArea } from "../area/AdminAreaContext";
import { useAdminOverview } from "../area/useAdminOverview";
import { useAdminQuery } from "../area/useAdminQuery";
import styles from "./OnboardingProgressPage.module.css";
import { buildProgress, type ChannelProgress, type OtherUnit, type ProgressStep, type ProgressUnit } from "./progressModel";

export interface OnboardingProgressPageProps {
  /** The clock for which contract periods are in effect (tests pass a fixed one). */
  now?: () => Date;
}

const whoDoesWhat = "DealerDynamo staff run these steps. If a step needs something from you, it says so here.";

const tones: Readonly<Record<string, Tone>> = {
  NotStarted: "neutral",
  InProgress: "info",
  WaitingOnProvider: "info",
  ActionRequired: "warn",
  Failed: "bad",
  Done: "good",
};

/** A read failed: access wording for a refusal, else the error with "Try again" when trying again can help. */
function ReadFailed({ error, onRetry }: { error: unknown; onRetry: () => void }) {
  if (error instanceof ApiError && error.status === 403) {
    return <ErrorState title="You do not have access to this right now" detail="If you think you should, ask the person who manages your account." />;
  }
  const detail = error instanceof ApiError || error instanceof NetworkError ? error.message : "Something went wrong. Try again.";
  const retry = !(error instanceof ApiError && error.status < 500);
  return <ErrorState title="Your onboarding progress could not be loaded" detail={detail} onRetry={retry ? onRetry : undefined} />;
}

function Step({ step }: { step: ProgressStep }) {
  return (
    <li className={styles.step}>
      <div className={styles.stepLine}>
        <span className={styles.stepName} data-step-name="">
          {step.name}
        </span>
        <Pill tone={tones[step.serverStatus] ?? "neutral"}>{step.status}</Pill>
      </div>
      {step.updatedAt !== null && formatInstant(step.updatedAt) !== "" && <p className={styles.muted}>Last changed {formatInstant(step.updatedAt)}</p>}
      {step.messages.map((message) => (
        <p key={message} className={styles.message}>
          {message}
        </p>
      ))}
    </li>
  );
}

/**
 * A unit of a channel (`channelName` names it in the not-in-contract line) or of "Other steps": no channel, and by type never not
 * in the contract, so that line cannot be reached for it.
 */
type UnitProps = { unit: ProgressUnit; channelName: string } | { unit: OtherUnit; channelName?: undefined };

function Unit({ unit, channelName }: UnitProps) {
  const headingId = useId();
  return (
    // A group, not a landmark: "Your dealership" is a unit of both channels.
    <div role="group" className={styles.unit} aria-labelledby={headingId}>
      <h3 id={headingId} className={styles.unitName}>
        {unit.name}
      </h3>
      {unit.notIncluded && channelName !== undefined ? (
        <p className={styles.line}>{channelName} is not in your contract for this store.</p>
      ) : (
        unit.groups.map((group) => (
          <div key={group.key} className={styles.group}>
            {group.heading !== undefined && <h4 className={styles.groupName}>{group.heading}</h4>}
            <ol className={styles.steps}>
              {group.steps.map((step) => (
                <Step key={step.key} step={step} />
              ))}
            </ol>
          </div>
        ))
      )}
    </div>
  );
}

function Channel({ channel }: { channel: ChannelProgress }) {
  const headingId = useId();
  return (
    <section className={styles.card} aria-labelledby={headingId}>
      <h2 id={headingId} className={styles.channelName}>
        {channel.name}
      </h2>
      <p className={styles.line}>{whoDoesWhat}</p>
      {channel.included === false ? (
        <p className={styles.line}>{channel.name} is not in your contract, so there is nothing to set up.</p>
      ) : (
        channel.units.map((unit) => <Unit key={unit.key} unit={unit} channelName={channel.name} />)
      )}
    </section>
  );
}

function OtherSteps({ units }: { units: readonly OtherUnit[] }) {
  const headingId = useId();
  return (
    <section className={styles.card} aria-labelledby={headingId}>
      <h2 id={headingId} className={styles.channelName}>
        Other steps
      </h2>
      {units.map((unit) => (
        <Unit key={unit.key} unit={unit} />
      ))}
    </section>
  );
}

/**
 * The dealer's onboarding progress (`/admin/onboarding`, and `/view-as/:tenantId/onboarding` for staff), read-only: per channel
 * (Texting, Email) the dealership's steps, then each store's by name, each with its dealer name, its status in words, when it last
 * changed and the server's message as given. Steps of the other account mode are left out (`serverStepsInMode`); a channel or store
 * not in the contract says so. One read per visit (dealer mode keeps nothing after the page closes; view-as keeps the area's five
 * minutes) and on "Refresh"; never polled. No actions. The shell renders the h1 and the title; headings start at h2; focus never moves.
 */
export function OnboardingProgressPage({ now = systemNow }: OnboardingProgressPageProps) {
  const area = useAdminArea();
  // Dealer mode: nothing kept after the page closes, so each visit reads. View-as: the hook's five minutes (each read is audited).
  const perVisit = area.mode === "dealer" ? { gcTime: 0 } : {};
  const overview = useAdminOverview();
  const onboarding = useAdminQuery("/api/admin/onboarding", {}, perVisit);
  const entitlements = useAdminQuery("/api/admin/entitlements", {}, perVisit);
  const [announcement, setAnnouncement] = useState("");

  const refresh = () => {
    setAnnouncement("");
    void onboarding.refetch().then((result) => {
      setAnnouncement(result.isSuccess ? "Refreshed" : "Your progress could not be refreshed");
    });
  };
  const live = (
    <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
      {announcement}
    </span>
  );

  if (overview.data === undefined || onboarding.data === undefined) {
    const failed = overview.data === undefined && overview.isError ? overview : onboarding.data === undefined && onboarding.isError ? onboarding : undefined;
    if (failed !== undefined) return <ReadFailed error={failed.error} onRetry={() => void failed.refetch()} />;
    return <Spinner label="Loading your onboarding progress" showLabel />;
  }
  if (entitlements.data === undefined && !entitlements.isError) {
    return <Spinner label="Loading your onboarding progress" showLabel />;
  }

  const progress = buildProgress({
    onboarding: onboarding.data,
    rooftops: overview.data.rooftops,
    channels: overview.data.channels,
    entitlements: entitlements.data,
    now: now(),
  });
  const refreshFailed = onboarding.isError && !onboarding.isFetching;

  return (
    <div className={styles.page}>
      <div className={styles.toolbar}>
        <Button variant="secondary" busy={onboarding.isFetching} onClick={refresh}>
          Refresh
        </Button>
        {live}
      </div>
      {refreshFailed && <p className={styles.line}>Your progress could not be refreshed. What you see is from the last read.</p>}
      {entitlements.data === undefined && <p className={styles.line}>We could not check your contract just now, so every step is shown.</p>}
      {progress.channels.map((channel) => (
        <Channel key={channel.channel} channel={channel} />
      ))}
      {progress.other.length > 0 && <OtherSteps units={progress.other} />}
    </div>
  );
}
