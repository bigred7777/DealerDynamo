import { useCallback, useState, type ReactNode } from "react";
import { systemNow } from "../../../app/clock";
import { Link, useSearchParams } from "react-router";
import { ApiError } from "../../../api/problem";
import { paths, wizardParams } from "../../../app/paths";
import { Banner, ErrorState, Spinner } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { useDealer, useDealerTenantId } from "../../dealers/useDealer";
import styles from "../Onboarding.module.css";
import { brandUnitOf, channelIncluded, stepKey, storeBrandUnits, unitKey, wizardSteps, type WizardStepState } from "../onboardingModel";
import { firstIncomplete } from "../onboardingStatus";
import type { Connection, TrackView } from "../types";
import { useOnboarding } from "../useOnboarding";
import { useWizardStep } from "../useWizardStep";
import { WizardLayout, type WizardStep } from "../WizardLayout";
import { BrandControls } from "./BrandControls";
import { BusinessDetailsStep } from "./managed/BusinessDetailsStep";
import { GoLiveStep } from "./managed/GoLiveStep";
import { PhoneNumberStep } from "./managed/PhoneNumberStep";
import { TestTextStep } from "./managed/TestTextStep";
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
    case "number":
      return <PhoneNumberStep {...props} />;
    case "test-send":
      return <TestTextStep {...props} />;
    case "live":
      return <GoLiveStep {...props} />;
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
 * (those steps come next) and no managed actions. Otherwise the rail shows the selected brand registration's steps (the group's, or a
 * store's own), then the selected store's steps, one panel at a time; brand, store and step are in the address
 * (`paths.dealerTexting`), the first step not done when none is given. A Closed dealer's wizard is read-only. Headings
 * start at h3; the tab never moves focus on arrival.
 */
export function TextingWizardPage({ now = systemNow }: TextingWizardPageProps) {
  const tenantId = useDealerTenantId();
  const { tenant, isClosed, rooftops } = useDealer(tenantId);
  const [searchParams, setSearchParams] = useSearchParams();
  // The store whose own registration was just started here (no unit at the server until its business details are saved).
  const [pendingBrand, setPendingBrand] = useState<string | null>(null);
  // The brand unit in the address, when it is a store of this dealer's with its own registration (or the one just started);
  // otherwise the group. The store in the address, when it is this dealer's; otherwise the first store.
  const askedBrand = searchParams.get(wizardParams.brand);
  const askedBrandId = rooftops.find((r) => r.id.toLowerCase() === askedBrand?.toLowerCase())?.id;
  const brandIn = useCallback(
    (tracks: readonly TrackView[]) =>
      askedBrandId !== undefined && (askedBrandId === pendingBrand || storeBrandUnits(tracks).includes(askedBrandId)) ? askedBrandId : null,
    [askedBrandId, pendingBrand],
  );
  const askedStore = searchParams.get(wizardParams.store);
  const store = rooftops.find((r) => r.id.toLowerCase() === askedStore?.toLowerCase())?.id ?? rooftops[0]?.id;
  const allSteps = useCallback(
    (tracks: readonly TrackView[], connections: readonly Connection[], when: Date) => ({
      brand: wizardSteps(tracks, connections, "SmsBrand", brandIn(tracks), when, "managed"),
      store: store === undefined ? [] : wizardSteps(tracks, connections, "SmsRooftop", store, when, "managed"),
    }),
    [brandIn, store],
  );
  const onboarding = useOnboarding(tenantId, {
    now,
    watch: (tracks, connections, when) => {
      const both = allSteps(tracks, connections, when);
      return [...both.brand, ...both.store].map((s) => s.status);
    },
  });
  const { ready } = onboarding;
  const brand = ready === undefined ? null : brandIn(ready.tracks);
  const shown = ready === undefined ? { brand: [], store: [] } : allSteps(ready.tracks, ready.connections, ready.serverNow());
  const steps = [...shown.brand, ...shown.store];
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
  const storeName = (id: string | null | undefined) => rooftops.find((r) => r.id === id)?.name ?? "the store";
  const brandName = brand === null ? tenant.name : storeName(brand);
  const storeUnits = [...new Set([...storeBrandUnits(ready.tracks), ...(brand === null ? [] : [brand])])];
  // Why a step cannot run yet: the brand steps need the ones before them; a store's steps need its own brand unit's steps (the group's,
  // until the store's own registration is done) and the store steps before them.
  const blockedFor = (step: WizardStepState): string | undefined => {
    if (step.definition.track === "SmsBrand") return blockedBy(shown.brand, shown.brand.indexOf(step));
    const unit = store === undefined ? null : brandUnitOf(ready.tracks, store);
    const unitSteps = wizardSteps(ready.tracks, ready.connections, "SmsBrand", unit, ready.serverNow(), "managed");
    const needed = step.definition.id === "number" ? unitSteps.filter((s) => s.definition.id !== "carrier-optout") : unitSteps;
    const fromBrand = needed.find((s) => s.status.state !== "done")?.definition.title;
    return fromBrand ?? blockedBy(shown.store, shown.store.indexOf(step));
  };
  const setView = (next: { brand?: string | null; store?: string; step?: string }) => {
    setSearchParams((previous) => {
      const params = new URLSearchParams(previous);
      if (next.brand !== undefined) {
        if (next.brand === null) params.delete(wizardParams.brand);
        else params.set(wizardParams.brand, next.brand);
      }
      if (next.store !== undefined) params.set(wizardParams.store, next.store);
      if (next.step !== undefined) params.set(wizardParams.step, next.step);
      return params;
    });
  };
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
      <BrandControls
        tenantId={tenantId}
        dealerName={tenant.name}
        stores={rooftops}
        tracks={ready.tracks}
        connections={ready.connections}
        brand={brand}
        storeUnits={storeUnits}
        store={store}
        readOnly={isClosed}
        onBrand={(next, register) => {
          if (register === true) setPendingBrand(next);
          setView({ brand: next, ...(register === true ? { step: "business-details" } : {}) });
        }}
        onStore={(next) => {
          setView({ store: next });
        }}
      />
      <WizardLayout
        ready={ready}
        label="Texting setup steps"
        current={selected.definition.id}
        onSelect={select}
        onSelectUnit={(track, rooftopId, stepId) => {
          if (track === "SmsBrand") setView({ brand: rooftopId, step: stepId });
          else if (rooftopId !== null) setView({ store: rooftopId, step: stepId });
        }}
        groups={[
          { label: brand === null ? `Brand: ${tenant.name} (whole group)` : `Brand: ${brandName} (registered separately)`, steps: shown.brand.map(railStep) },
          ...(store === undefined
            ? []
            : [
                {
                  label: `Store: ${storeName(store)} (texts under ${brandUnitOf(ready.tracks, store) === null ? "the group's registration" : "its own registration"})`,
                  steps: shown.store.map(railStep),
                },
              ]),
        ]}
      >
        <div key={stepKey(selected.definition.track, selected.rooftopId, selected.definition.id)}>
          {stepComponent({
            tenantId,
            dealerName: tenant.name,
            step: selected,
            ready,
            onRefresh: onboarding.refetch,
            readOnly: isClosed,
            suspended: tenant.status === "Suspended",
            unitName: selected.definition.track === "SmsBrand" ? brandName : storeName(selected.rooftopId),
            blockedBy: blockedFor(selected),
            unavailable:
              selected.definition.track === "SmsRooftop" && !channelIncluded("Sms", ready.entitlements, selected.rooftopId, at)
                ? `Texting is not in ${storeName(selected.rooftopId)}'s contract. Add it in Contract limits first.`
                : undefined,
          })}
        </div>
      </WizardLayout>
    </div>
  );
}
