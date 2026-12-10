import { useEffect, useRef } from "react";
import { Banner } from "../../ui";
import styles from "./Onboarding.module.css";
import { describeStepError } from "./onboardingReasons";
import { ReasonLines } from "./ReasonLines";
import { stepForServerStep } from "./stepCatalog";
import type { OnboardingTrack } from "./types";
import type { ActionOutcome as Outcome } from "./useProvisioningAction";

export interface ActionOutcomeProps<TData> {
  outcome: Outcome<TData> | undefined;
  /** The track, to name a step the server says must be finished first. */
  track: OnboardingTrack;
  /** What a successful run did, in words; nothing is shown for success without it. */
  doneText?: string | undefined;
  /** What to say when the result could not be confirmed (default: the status was read again; check it first). */
  unconfirmedText?: string | undefined;
  /** Re-read, for "someone else changed this" (412/428). */
  onReload?: (() => void) | undefined;
  /** Field errors are shown on the caller's form: say so instead of the generic words. */
  hasFieldErrors?: boolean | undefined;
}

/**
 * The result of the last run of a step's action, under its inputs. Mounted when the result arrives and focused (it is a `bad` alert
 * or a status), so the person who pressed the button hears it; a later re-read does not re-announce it.
 */
export function ActionOutcome<TData>({ outcome, track, doneText, unconfirmedText, onReload, hasFieldErrors = false }: ActionOutcomeProps<TData>) {
  const ref = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (outcome !== undefined) ref.current?.focus();
  }, [outcome]);
  if (outcome === undefined || (outcome.kind === "done" && doneText === undefined)) return null;

  let banner;
  switch (outcome.kind) {
    case "done":
      banner = <Banner tone="good" title={doneText ?? ""} />;
      break;
    case "unconfirmed":
      banner = (
        <Banner tone="bad" title="We could not confirm whether this worked.">
          <p className={styles.line}>
            {unconfirmedText ?? "The status shown here has been read again. Check it before you run the step again."}
          </p>
        </Banner>
      );
      break;
    case "busy":
      banner = (
        <Banner tone="warn" title="Another setup step for this dealer was running, so this one did not start.">
          <p className={styles.line}>The status shown here has been read again. Check it before you run anything.</p>
        </Banner>
      );
      break;
    case "stale":
      banner = (
        <Banner
          tone="bad"
          title="Someone else changed this after you opened it, so nothing was changed."
          action={onReload === undefined ? undefined : { label: "Reload", onClick: onReload }}
        >
          <p className={styles.line}>What you entered is still here.</p>
        </Banner>
      );
      break;
    case "forbidden":
      banner = <Banner tone="bad" title="You do not have access to change this dealer's setup. If you think you should, ask whoever manages staff accounts." />;
      break;
    case "refused": {
      const blocking = outcome.blockingStep === undefined ? undefined : stepForServerStep(track, outcome.blockingStep);
      if (outcome.code === undefined) {
        banner = (
          <Banner tone="bad" title={hasFieldErrors && outcome.fieldErrors !== undefined ? "Correct the fields marked with a problem, then try again." : "The step was refused."}>
            {blocking !== undefined && <p className={styles.line}>Finish "{blocking.title}" first.</p>}
          </Banner>
        );
      } else {
        banner = (
          <Banner tone="bad" title={describeStepError(outcome.code).title}>
            {blocking !== undefined && <p className={styles.line}>Finish "{blocking.title}" first.</p>}
            <ReasonLines code={outcome.code} />
          </Banner>
        );
      }
      break;
    }
  }
  return (
    <div ref={ref} tabIndex={-1} className={styles.bannerWrap}>
      {banner}
    </div>
  );
}
