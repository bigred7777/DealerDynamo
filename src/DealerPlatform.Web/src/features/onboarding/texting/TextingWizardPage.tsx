import { useCallback, type ReactNode } from "react";
import { Link } from "react-router";
import { ApiError } from "../../../api/problem";
import { paths } from "../../../app/paths";
import { Banner, ErrorState, Spinner } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { useDealer, useDealerTenantId } from "../../dealers/useDealer";
import styles from "../Onboarding.module.css";
import { channelIncluded, stepKey, unitKey, wizardSteps, type WizardStepState } from "../onboardingModel";
import { firstIncomplete } from "../onboardingStatus";
import type { Connection, TrackView } from "../types";
import { useOnboarding } from "../useOnboarding";
import { useWizardStep } from "../useWizardStep";
import { WizardLayout, type WizardStep } from "../WizardLayout";
import { BusinessDetailsStep } from "./managed/BusinessDetailsStep";
import { CampaignStep } from "./managed/CampaignStep";
import { CarrierOptOutStep } from "./managed/CarrierOptOutStep";
import { MessagingServiceStep } from "./managed/MessagingServiceStep";
import { RegisterBrandStep } from "./managed/RegisterBrandStep";
import { RegisterBusinessStep } from "./managed/RegisterBusinessStep";
import { TwilioAccountStep } from "./managed/TwilioAccountStep";
import type { TextingStepProps } from "./stepProps";

export interface TextingWizardPageProps {
  /** The clock (tests fix it; the app leaves it out). */
  now?: (() => Date) | undefined;
}

// The one place in this folder that reads the real clock: the default for the injected `now`.
// eslint-disable-next-line no-restricted-syntax
const systemNow = () => new Date();

const retryable = (error: unknown) => !(error instanceof ApiError) || error.status >= 500;

/** The step component for a texting step. */
function stepComponent(props: TextingStepProps): ReactNode {
  switch (props.step.definition.id) {
    case "business-details":
      return <BusinessDetailsStep {...props} />;
    case "subaccount":
      return <TwilioAccountStep {...props} />;
    case "business-profile":
      return <RegisterBusinessStep {...props} />;
    case "brand":
      return <RegisterBrandStep {...props} />;
    case "campaign":
      return <CampaignStep {...props} />;
    case "messaging-service":
      return <MessagingServiceStep {...props} />;
    case "carrier-optout":
      return <CarrierOptOutStep {...props} />;
    default:
      return null;
  }
}

/** The first step before `index` in `steps` that is not done, by title. */
function blockedBy(steps: readonly WizardStepState[], index: number): string | undefined {
  return steps.slice(0, index).find((s) => s.status.state !== "done")?.definition.title;
}

const railStep = (s: WizardStepState): WizardStep => ({
  id: s.definition.id,
  unitKey: unitKey(s.definition.track, s.rooftopId),
  title: s.definition.title,
  status: s.status,
});

/**
 * The Texting tab of a dealer's page (inside `DealerLayout`): the onboarding wizard for texting in managed mode (DealerDynamo's own
 * Twilio account). Texting not in the contract: a notice linking to Contract limits, and no steps. A bring-your-own dealer: a notice
 * (those steps come next) and no managed actions. Otherwise the rail shows the brand's steps, one panel at a time; the selected step is
 * in the address (`paths.dealerTexting`), the first step not done when none is given. A Closed dealer's wizard is read-only. Headings
 * start at h3; the tab never moves focus on arrival.
 */
export function TextingWizardPage({ now = systemNow }: TextingWizardPageProps) {
  const tenantId = useDealerTenantId();
  const { tenant, isClosed } = useDealer(tenantId);
  const brandSteps = useCallback(
    (tracks: readonly TrackView[], connections: readonly Connection[], when: Date) => wizardSteps(tracks, connections, "SmsBrand", null, when, "managed"),
    [],
  );
  const onboarding = useOnboarding(tenantId, { now, watch: (tracks, connections, when) => brandSteps(tracks, connections, when).map((s) => s.status) });
  const { ready } = onboarding;
  const steps = ready === undefined ? [] : brandSteps(ready.tracks, ready.connections, ready.serverNow());
  const { current, select } = useWizardStep(
    steps.map((s) => s.definition.id),
    ready === undefined ? undefined : (firstIncomplete(steps) ?? steps[0])?.definition.id,
  );

  if (tenant === undefined) return null;
  const failed = [onboarding.overview, onboarding.connections, onboarding.entitlements].find((q) => q.isError && q.data === undefined)?.error;
  if (ready === undefined) {
    if (failed !== undefined) {
      const forbidden = failed instanceof ApiError && failed.status === 403;
      return (
        <ErrorState
          headingLevel={3}
          title="The texting setup could not be loaded."
          detail={forbidden ? "You do not have access to this dealer's setup. If you think you should, ask whoever manages staff accounts." : "Nothing was changed."}
          onRetry={
            retryable(failed)
              ? () => {
                  void onboarding.overview.refetch();
                  void onboarding.connections.refetch();
                  void onboarding.entitlements.refetch();
                }
              : undefined
          }
        />
      );
    }
    return (
      <div className={styles.loading}>
        <Spinner label="Loading the texting setup" />
      </div>
    );
  }

  const closedLine = isClosed && <p className={styles.line}>This dealer is closed, so nothing on this tab can be changed.</p>;
  const at = now();
  const included =
    channelIncluded("Sms", ready.entitlements, null, at) || tenant.rooftops.some((r) => channelIncluded("Sms", ready.entitlements, r.id, at));
  if (!included) {
    return (
      <div className={styles.page}>
        {closedLine}
        <p className={styles.line}>Texting is not in this dealer's contract, so there is nothing to set up yet.</p>
        <p className={styles.line}>
          <Link to={paths.dealerLimits(tenantId)}>Add texting in Contract limits</Link>
        </p>
      </div>
    );
  }
  if (onboarding.isDealerOwned("Sms") === true) {
    return (
      <div className={styles.page}>
        {closedLine}
        <p className={styles.line}>This dealer texts through its own Twilio account (bring-your-own).</p>
        <p className={styles.line}>Setting up a bring-your-own account here is the next piece of work in this console. Nothing is created in DealerDynamo's Twilio account for it.</p>
      </div>
    );
  }

  const selected = steps.find((s) => s.definition.id === current) ?? steps[0];
  if (selected === undefined) return null;
  const index = steps.indexOf(selected);
  const refreshWarning =
    onboarding.refreshProblem === undefined
      ? undefined
      : onboarding.refreshProblem === "forbidden"
        ? "You no longer have access to this dealer's setup, so what is shown may be out of date."
        : "The texting setup could not be refreshed, so what is shown may be out of date.";

  return (
    <div className={styles.page}>
      <p className={styles.line}>
        Set up texting for {tenant.name} in DealerDynamo's own Twilio account. Each step says what it does and who or what completes it.
      </p>
      {closedLine}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden} data-testid="texting-announcer">
        {refreshWarning ?? ""}
      </span>
      {refreshWarning !== undefined && (
        <Banner
          tone="warn"
          live={false}
          title={refreshWarning}
          action={
            retryable(onboarding.overview.error)
              ? {
                  label: "Try again",
                  onClick: () => {
                    void onboarding.refetch();
                  },
                }
              : undefined
          }
        />
      )}
      <WizardLayout ready={ready} label="Texting setup steps" current={selected.definition.id} onSelect={select} groups={[{ label: `Brand: ${tenant.name} (whole group)`, steps: steps.map(railStep) }]}>
        <div key={stepKey(selected.definition.track, selected.rooftopId, selected.definition.id)}>
          {stepComponent({
            tenantId,
            dealerName: tenant.name,
            step: selected,
            ready,
            onRefresh: onboarding.refetch,
            readOnly: isClosed,
            suspended: tenant.status === "Suspended",
            unitName: tenant.name,
            blockedBy: blockedBy(steps, index),
          })}
        </div>
      </WizardLayout>
    </div>
  );
}
