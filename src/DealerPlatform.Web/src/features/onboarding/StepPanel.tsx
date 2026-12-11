import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { Banner, Button } from "../../ui";
import shared from "../../ui/shared.module.css";
import styles from "./Onboarding.module.css";
import type { WizardStepState } from "./onboardingModel";
import { useStepError } from "./reasonChannel";
import { formatInstant } from "./onboardingStatus";
import { ReasonLines } from "./ReasonLines";
import { SetStepDialog } from "./SetStepDialog";
import { StatusLabel } from "./StatusLabel";
import { StepCodeContext } from "./stepCodeContext";
import type { OnboardingTrack } from "./types";
import { StepReadOnlyContext } from "./stepReadOnly";
import { useWizard } from "./wizardContext";

/**
 * The manual step's "Mark as done": what marking it done means. Shown only for a step whose catalog definition is manual (a step the
 * server completes never gets the control, whatever the page passes).
 */
export interface ManualStepOptions {
  tenantId: string;
  /** What marking it done means, in plain words, for the confirmation. */
  confirmation: ReactNode;
  /** The confirmation's title (default "Mark {step} as done?"), for a step whose sign-off needs plainer words ("Put the store live?"). */
  confirmTitle?: string | undefined;
  /** The confirming button's words (default "Mark as done"). */
  confirmLabel?: string | undefined;
  /** Why it cannot be marked done yet ("Finish "Test text" first."), shown instead of the button. */
  unavailable?: ReactNode;
  /** Help under the reason field (for the carrier opt-out: give the Twilio Support ticket number). */
  reasonHelp?: string | undefined;
}

export interface StepPanelProps {
  step: WizardStepState;
  /** When the onboarding was last read (milliseconds), for "This page last refreshed at". */
  lastRefreshed: number;
  /** Re-read the onboarding ("Refresh now"). Never re-runs an action. */
  onRefresh: () => unknown;
  /** The step's action, when it can be run now (the caller confirms dangerous ones first). Never shown while the step waits. */
  onRun?: (() => void) | undefined;
  runLabel?: string | undefined;
  /** The action is running: the button shows it and ignores presses. */
  runBusy?: boolean | undefined;
  /** Why the action cannot be run now, shown instead of the button (for example "Not available while the dealer is Suspended"). */
  runUnavailable?: ReactNode;
  /** A step completed by hand: offers "Mark as done" with a reason and a confirmation. */
  manual?: ManualStepOptions | undefined;
  /**
   * Nothing can be changed (a Closed dealer): no action, no "Mark as done"; the inputs are inside a disabled fieldset and
   * `useStepReadOnly()` tells them to show values as text. The status and Next stay.
   */
  readOnly?: boolean | undefined;
  /** The result of the last run (`ActionOutcome`), under the inputs. */
  outcome?: ReactNode;
  /** The step's inputs. They stay mounted whatever the status does, so nothing typed is lost. */
  children?: ReactNode;
}

const providerOf = (track: OnboardingTrack) => (track.startsWith("Sms") ? "Twilio" : "SendGrid");

/**
 * One step's panel, inside `WizardLayout`: its heading ("Step 4: Campaign", focusable, focused when the person chooses the step),
 * the server's status in words, what the step does and who or what completes it, then by status:
 * - Waiting: what is happening, "Last changed {time}" (when the step was submitted, or last written), that the provider is asked
 *   every 15 minutes, "This page last refreshed at {time}"
 *   and "Refresh now" (a re-read only; re-running a waiting step's action would only delay the next check).
 * - In progress: that it is running now and the page refreshes by itself.
 * - Needs attention or Failed: the reason and what to do, with the codes for support; an unfinished step says "This did not finish.
 *   Run it again." with the reason when there is one. The inputs stay.
 * - Done with a note: the warning (or "on its way") under the status.
 * Then the inputs, the last run's outcome, and the actions: the step's action (when given), "Mark as done" for a step completed by
 * hand (never for a step the server completes), and "Next", enabled only when the server says the step is Done.
 */
export function StepPanel({ step, lastRefreshed, onRefresh, onRun, runLabel, runBusy = false, runUnavailable, manual, readOnly = false, outcome, children }: StepPanelProps) {
  const describeStepError = useStepError();
  const wizard = useWizard();
  const headingId = useId();
  const nextHelpId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const [marking, setMarking] = useState(false);
  const { definition, status, view } = step;
  const number = wizard?.numberOf(definition.id);
  const next = wizard?.nextOf(definition.id);
  const done = status.state === "done";
  const provider = providerOf(definition.track);

  let statusDetail: ReactNode = null;
  if (status.state === "waiting") {
    statusDetail = (
      <>
        {definition.waitingNote !== undefined && <p className={styles.line}>{definition.waitingNote}</p>}
        <ul className={styles.facts}>
          {view?.updatedAt != null && <li>Last changed {formatInstant(view.updatedAt)}</li>}
          <li>We ask {provider} for the result every 15 minutes.</li>
        </ul>
      </>
    );
  } else if (status.state === "inProgress" && status.polls === "fast") {
    statusDetail = <p className={styles.line}>This step is running now. This page refreshes by itself.</p>;
  } else if (status.state === "needsAttention" && status.unfinished === true) {
    statusDetail = (
      <Banner tone="warn" live={false} title="This did not finish. Run it again.">
        <p className={styles.line}>Running it again is safe: it checks what already exists before creating anything.</p>
        {status.code === undefined ? (
          view?.updatedAt != null && <p className={styles.line}>It started {formatInstant(view.updatedAt)}.</p>
        ) : (
          <>
            <p className={styles.line}>Reason: {describeStepError(status.code).title}</p>
            <p className={styles.line}>Code for support: {status.code}</p>
          </>
        )}
      </Banner>
    );
  } else if (status.state === "needsAttention" || status.state === "failed") {
    statusDetail =
      status.code === undefined ? (
        <Banner tone={status.state === "failed" ? "bad" : "warn"} live={false} title={status.state === "failed" ? "Staff marked this step as failed." : "This step needs attention."}>
          <p className={styles.line}>Check with whoever changed it last before going on.</p>
        </Banner>
      ) : (
        <Banner tone={status.state === "failed" ? "bad" : "warn"} live={false} title={describeStepError(status.code).title}>
          <ReasonLines code={status.code} />
        </Banner>
      );
  } else if (done && status.code !== undefined) {
    statusDetail = (
      <Banner tone={status.note === "info" ? "info" : "warn"} live={false} title={describeStepError(status.code).title}>
        <ReasonLines code={status.code} />
      </Banner>
    );
  }

  // The code for support shown above, if any: the unfinished, needs-attention, failed and done-with-a-note banners give it.
  const shownCode =
    status.code !== undefined && (status.state === "needsAttention" || status.state === "failed" || done) ? status.code : undefined;

  // After "Mark as done", the button that opened the dialog goes once the re-read shows the step done: the heading takes focus then.
  const focusAfterMark = useRef(false);
  const markShown = definition.manual && manual !== undefined && !readOnly && !done;
  useEffect(() => {
    if (markShown || !focusAfterMark.current) return;
    focusAfterMark.current = false;
    headingRef.current?.focus();
  }, [markShown]);

  const runShown = !readOnly && onRun !== undefined && runLabel !== undefined && runUnavailable === undefined && status.state !== "waiting";
  const showRefresh = status.state === "waiting" || (status.state === "inProgress" && status.polls === "fast");
  const canMark = markShown;

  return (
    <StepCodeContext.Provider value={shownCode}>
      <section aria-labelledby={headingId} className={styles.panel}>
        <div className={styles.panelHeader}>
          <h3 id={headingId} ref={headingRef} tabIndex={-1} className={styles.heading} data-wizard-heading="">
            {number === undefined ? definition.title : `Step ${String(number)}: ${definition.title}`}
          </h3>
          <StatusLabel status={status} />
        </div>
        <p className={styles.line}>{definition.description}</p>
        {statusDetail}
        {showRefresh && (
          <div className={styles.refresh}>
            <p className={styles.muted}>This page last refreshed at {lastRefreshed > 0 ? formatInstant(lastRefreshed) : "(not yet)"}.</p>
            <Button
              variant="secondary"
              onClick={() => {
                void onRefresh();
              }}
            >
              Refresh now
            </Button>
          </div>
        )}
        <p className={styles.muted}>{definition.completedBy}</p>
        {children !== undefined && children !== null && (
          <StepReadOnlyContext.Provider value={readOnly}>
            <fieldset disabled={readOnly} className={styles.fieldset}>
              <legend className={shared.visuallyHidden}>{definition.title}</legend>
              <div className={styles.inputs}>{children}</div>
            </fieldset>
          </StepReadOnlyContext.Provider>
        )}
        {outcome}
        <div className={styles.actions}>
          {runShown && (
            <Button variant="primary" busy={runBusy} onClick={onRun}>
              {runLabel}
            </Button>
          )}
          {!readOnly && runUnavailable !== undefined && runUnavailable !== null && <div className={styles.muted}>{runUnavailable}</div>}
          {canMark && manual.unavailable !== undefined && manual.unavailable !== null && <div className={styles.muted}>{manual.unavailable}</div>}
          {canMark && (manual.unavailable === undefined || manual.unavailable === null) && (
            <Button
              variant="primary"
              onClick={() => {
                setMarking(true);
              }}
            >
              Mark as done
            </Button>
          )}
          {next !== undefined && (
            <>
              <Button
                variant="secondary"
                className={styles.next}
                disabled={!done}
                aria-describedby={done ? undefined : nextHelpId}
                onClick={() => {
                  wizard?.select(next.id);
                }}
              >
                Next: {next.title}
              </Button>
              {!done && (
                <p id={nextHelpId} className={styles.muted}>
                  Next is available once this step is done.
                </p>
              )}
            </>
          )}
        </div>
        {marking && manual !== undefined && definition.serverStep !== null && (
          <SetStepDialog
            tenantId={manual.tenantId}
            track={definition.track}
            rooftopId={step.rooftopId}
            step={definition.serverStep}
            openedWith={view}
            target="Done"
            title={manual.confirmTitle ?? `Mark ${lowerFirst(definition.title)} as done?`}
            confirmLabel={manual.confirmLabel ?? "Mark as done"}
            reasonHelp={manual.reasonHelp}
            doneMessage={`${definition.title} marked as done.`}
            onClose={() => {
              setMarking(false);
            }}
            onDone={() => {
              focusAfterMark.current = true;
              setMarking(false);
            }}
          >
            {manual.confirmation}
          </SetStepDialog>
        )}
      </section>
    </StepCodeContext.Provider>
  );
}

function lowerFirst(text: string): string {
  return text.length === 0 ? text : text.charAt(0).toLowerCase() + text.slice(1);
}
