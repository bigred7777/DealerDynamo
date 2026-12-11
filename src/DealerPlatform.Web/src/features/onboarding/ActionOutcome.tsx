import { useContext, useEffect, useRef } from "react";
import { Banner, Button } from "../../ui";
import type { TaggedOutcome } from "./actionStore";
import styles from "./Onboarding.module.css";
import { useStepError } from "./reasonChannel";
import { ReasonLines } from "./ReasonLines";
import { StepCodeContext } from "./stepCodeContext";
import { findStep } from "./stepCatalog";
import { brandUnitOf } from "./onboardingModel";
import type { OnboardingTrack, StepView } from "./types";
import { useWizard } from "./wizardContext";

export interface ActionOutcomeProps {
  /** The owner step's last outcome (`useProvisioningAction().outcome`); another step's is never passed here. */
  outcome: TaggedOutcome | undefined;
  /** The step the outcome belongs to: its unit, for a blocking step of another track, and its current state, to hide an old outcome. */
  owner: { track: OnboardingTrack; rooftopId: string | null; view: StepView | undefined };
  /** Called once the outcome has been shown and focused, so it does not take focus again (`useProvisioningAction().shown`). */
  onShown: (serial: number) => void;
  /**
   * The tab's tracks, in lookup order, to name a step the server says must be finished first: the step's own track first, then the
   * brand or group track of the same channel (a store's phone number waits for the brand's messaging service).
   */
  tracks: readonly OnboardingTrack[];
  /** What a successful run did, in words; nothing is shown for this person's own success without it. */
  doneText?: string | undefined;
  /** What to say when the result could not be confirmed (default: the status was read again; check it first). */
  unconfirmedText?: string | undefined;
  /** Re-read, for "someone else changed this" (412/428). */
  onReload?: (() => void) | undefined;
  /** Field errors are shown on the caller's form: say so instead of the generic words. */
  hasFieldErrors?: boolean | undefined;
}

/**
 * The result of the last run of a step's action, under its inputs. It takes focus only when it arrived while its step was shown (it
 * is then a `bad` alert or a status the person hears); an outcome that arrived while the person was on another step was announced by
 * the layout and is shown here without focus. A re-read does not re-announce it. A step the server names as blocking gets a button
 * that opens it, when it is in the rail.
 */
export function ActionOutcome({ outcome, owner, onShown, tracks, doneText, unconfirmedText, onReload, hasFieldErrors = false }: ActionOutcomeProps) {
  const describeStepError = useStepError();
  const wizard = useWizard();
  const codeShownAbove = useContext(StepCodeContext);
  const ref = useRef<HTMLDivElement>(null);
  const serial = outcome?.serial;
  const focus = outcome?.focus === true;
  useEffect(() => {
    if (serial === undefined || !focus) return;
    ref.current?.focus();
    onShown(serial);
  }, [serial, focus, onShown]);
  if (outcome === undefined) return null;
  // The step moved on since (a later status or change, not this action's): the outcome is old, so it is not shown under it.
  const now = owner.view === undefined ? undefined : `${owner.view.status}|${owner.view.updatedAt ?? ""}`;
  if (outcome.signature !== undefined && now !== undefined && now !== outcome.signature) return null;
  const result = outcome.outcome;
  // The re-read after the action did not land in time; a read since then (by a poll or "Refresh now") shows the status, so the line goes.
  const unread = outcome.unread === true && (wizard === undefined || outcome.unreadAfter === undefined || wizard.readSerial <= outcome.unreadAfter);
  const unreadLine = unread && (
    <p className={styles.line}>The status could not be read again yet. "Refresh now" or reloading the page will show it.</p>
  );
  if (result.kind === "done" && !result.already && doneText === undefined && !unread) return null;

  const blockingLine = (name: string | undefined) => {
    if (name === undefined) return null;
    const step = findStep(tracks, name, wizard?.mode);
    if (step === undefined) return <p className={styles.line}>Finish the step "{name}" first.</p>;
    // The step's unit: the owner's, or, for a store's step blocked by a brand step, the store's own brand unit.
    const rooftopId =
      step.track === owner.track ? owner.rooftopId : owner.track === "SmsRooftop" && step.track === "SmsBrand" && owner.rooftopId !== null && wizard !== undefined
        ? brandUnitOf(wizard.tracks, owner.rooftopId)
        : null;
    // A store's step needs its store: one this outcome cannot name is not offered (the page could not show it).
    const storeTrack = step.track === "SmsRooftop" || step.track === "EmailRooftopDomain";
    const reachable = wizard !== undefined && !(storeTrack && rooftopId === null) && wizard.canSelectStep(step.track, rooftopId, step.id);
    const ofStore = step.track !== owner.track && rooftopId !== null;
    return (
      <div className={styles.refresh}>
        <p className={styles.line}>
          Finish "{step.title}"{ofStore ? " of the store's own registration" : ""} first.
        </p>
        {reachable && (
          <Button
            variant="link"
            onClick={() => {
              wizard.selectStep(step.track, rooftopId, step.id);
            }}
          >
            Go to {step.title}
          </Button>
        )}
      </div>
    );
  };

  let banner;
  switch (result.kind) {
    case "done":
      banner = result.already ? (
        <Banner live={focus} tone="info" title="This was already under way, so nothing new was started.">
          <p className={styles.line}>Someone else may have run it. Its status is shown above.</p>
        </Banner>
      ) : (
        <Banner live={focus} tone="good" title={doneText ?? "The step ran."} />
      );
      break;
    case "unconfirmed":
      banner = (
        <Banner live={focus} tone="bad" title="We could not confirm whether this worked.">
          <p className={styles.line}>{unconfirmedText ?? "The status shown here has been read again. Check it before you run the step again."}</p>
        </Banner>
      );
      break;
    case "busy":
      banner = (
        <Banner live={focus} tone="warn" title="Another setup step for this dealer was running, so this one did not start.">
          <p className={styles.line}>The status shown here has been read again. Check it before you run anything.</p>
        </Banner>
      );
      break;
    case "stale":
      banner = (
        <Banner
          live={focus}
          tone="bad"
          title="Someone else changed this after you opened it, so nothing was changed."
          action={onReload === undefined ? undefined : { label: "Reload", onClick: onReload }}
        >
          <p className={styles.line}>What you entered is still here.</p>
        </Banner>
      );
      break;
    case "forbidden":
      banner = <Banner live={focus} tone="bad" title="You do not have access to change this dealer's setup. If you think you should, ask whoever manages staff accounts." />;
      break;
    case "refused":
      if (result.code !== undefined) {
        // The step's status above shows this very code with its codes for support: not repeated here (only then).
        const codesAbove = codeShownAbove === result.code;
        banner = (
          <Banner live={focus} tone="bad" title={describeStepError(result.code).title}>
            {blockingLine(result.blockingStep)}
            <ReasonLines code={result.code} codes={!codesAbove} />
          </Banner>
        );
      } else if (hasFieldErrors && result.fieldErrors !== undefined) {
        banner = <Banner live={focus} tone="bad" title="Correct the fields marked with a problem, then try again." />;
      } else {
        banner = (
          <Banner live={focus} tone="bad" title="The step was refused.">
            {blockingLine(result.blockingStep)}
            <p className={styles.line}>{result.message}</p>
            <p className={styles.line}>Check the step's status, and report it to engineering if it keeps happening.</p>
          </Banner>
        );
      }
      break;
  }
  return (
    <div ref={ref} tabIndex={-1} className={styles.bannerWrap}>
      {banner}
      {unreadLine}
    </div>
  );
}
