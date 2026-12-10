import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useState, type ReactNode } from "react";
import { systemNow } from "../../../app/clock";
import { Link, useSearchParams } from "react-router";
import { ApiError } from "../../../api/problem";
import { paths, wizardParams } from "../../../app/paths";
import { Banner, ErrorState, Field, Select, Spinner } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { useDealer, useDealerTenantId } from "../../dealers/useDealer";
import type { Entitlement } from "../../limits/limitRows";
import { entitlementsKey } from "../../limits/useContractLimits";
import styles from "../Onboarding.module.css";
import { brandUnitOf, channelIncluded, isDealerOwned, stepKey, storeBrandUnits, unitKey, wizardSteps, type WizardStepState } from "../onboardingModel";
import { firstIncomplete } from "../onboardingStatus";
import type { AccountMode } from "../stepCatalog";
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
import { DriftBanners } from "./own/DriftBanner";
import { driftsOf } from "./own/drift";
import { OwnAccountStep } from "./own/OwnAccountStep";
import { OwnCarrierOptOutStep } from "./own/OwnCarrierOptOutStep";
import { OwnKeysStep } from "./own/OwnKeysStep";
import { OwnNumberStep } from "./own/OwnNumberStep";
import { OwnServiceStep } from "./own/OwnServiceStep";
import type { TextingStepProps } from "./stepProps";

export interface TextingWizardPageProps {
  /** The clock (tests fix it; the app leaves it out). */
  now?: (() => Date) | undefined;
}


const retryable = (error: unknown) => !(error instanceof ApiError) || error.status >= 500;

/** The step component for a texting step (in bring-your-own mode, its own carrier opt-out wording). */
function stepComponent(props: TextingStepProps, mode: AccountMode): ReactNode {
  switch (props.step.definition.id) {
    case "own-account":
      return <OwnAccountStep {...props} />;
    case "own-keys":
      return <OwnKeysStep {...props} />;
    case "own-service":
      return <OwnServiceStep {...props} />;
    case "own-number":
      return <OwnNumberStep {...props} />;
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
      return mode === "dealerOwned" ? <OwnCarrierOptOutStep {...props} /> : <CarrierOptOutStep {...props} />;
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
 * The Texting tab of a dealer's page (inside `DealerLayout`): the onboarding wizard for texting. Texting not in the contract: a notice
 * linking to Contract limits, and no steps. The mode is the server's rule (`isDealerOwned`: the connections, else the contract limit):
 * - managed (DealerDynamo's own Twilio account): the rail shows the selected brand registration's steps (the group's, or a store's
 *   own), then the selected store's steps.
 * - bring-your-own (the dealer's own Twilio account): the group's steps (Twilio account, Keys, Choose messaging service, Carrier
 *   opt-out), then the selected store's (Choose number, Test text, Go live), with the drift banners above the step. A store with its
 *   own registration gets a line and no steps (engineering sets that up). A dealer with the limit granted and no connection starts at
 *   the Twilio account step.
 * One panel at a time; brand, store and step are in the address (`paths.dealerTexting`), the first step not done when none is given.
 * A Closed dealer's wizard is read-only. Headings start at h3; the tab never moves focus on arrival.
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
  // Bring-your-own: only the group's registration is set up here (a store on its own registration needs engineering).
  const brandIn = useCallback(
    (tracks: readonly TrackView[], mode: AccountMode) =>
      mode === "managed" && askedBrandId !== undefined && (askedBrandId === pendingBrand || storeBrandUnits(tracks).includes(askedBrandId)) ? askedBrandId : null,
    [askedBrandId, pendingBrand],
  );
  const askedStore = searchParams.get(wizardParams.store);
  const store = rooftops.find((r) => r.id.toLowerCase() === askedStore?.toLowerCase())?.id ?? rooftops[0]?.id;
  const allSteps = useCallback(
    (tracks: readonly TrackView[], connections: readonly Connection[], when: Date, mode: AccountMode) => {
      // A store on its own registration has no steps here in bring-your-own mode.
      const storeShown = store !== undefined && !(mode === "dealerOwned" && storeBrandUnits(tracks).includes(store));
      return {
        brand: wizardSteps(tracks, connections, "SmsBrand", brandIn(tracks, mode), when, mode),
        store: storeShown ? wizardSteps(tracks, connections, "SmsRooftop", store, when, mode) : [],
      };
    },
    [brandIn, store],
  );
  // The polling rule is handed the tracks and connections; the contract limits it needs for the mode come from their query's data,
  // so the first polling decision already uses the right mode.
  const queryClient = useQueryClient();
  const onboarding = useOnboarding(tenantId, {
    now,
    watch: (tracks, connections, when) => {
      const limits = queryClient.getQueryData<Entitlement[]>(entitlementsKey(tenantId)) ?? [];
      const both = allSteps(tracks, connections, when, isDealerOwned("Sms", connections, limits, now()) ? "dealerOwned" : "managed");
      return [...both.brand, ...both.store].map((s) => s.status);
    },
  });
  const { ready } = onboarding;
  const mode: AccountMode = ready !== undefined && isDealerOwned("Sms", ready.connections, ready.entitlements, now()) ? "dealerOwned" : "managed";
  const brand = ready === undefined ? null : brandIn(ready.tracks, mode);
  const shown = ready === undefined ? { brand: [], store: [] } : allSteps(ready.tracks, ready.connections, ready.serverNow(), mode);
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
    const unitSteps = wizardSteps(ready.tracks, ready.connections, "SmsBrand", unit, ready.serverNow(), mode);
    const needed = step.definition.id === "number" || step.definition.id === "own-number" ? unitSteps.filter((s) => s.definition.id !== "carrier-optout") : unitSteps;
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
        {mode === "dealerOwned"
          ? `Set up texting for ${tenant.name} in the dealer's own Twilio account (bring-your-own). Nothing is created or bought in that account; DealerDynamo connects what the dealer already has. Each step says what it does and who or what completes it.`
          : `Set up texting for ${tenant.name} in DealerDynamo's own Twilio account. Each step says what it does and who or what completes it.`}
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
      {mode === "dealerOwned" ? (
        <div className={styles.selectors}>
          <Field label="Store" help="The store whose number, test text and sign-off are shown.">
            <Select
              value={store ?? ""}
              className={styles.selector}
              onChange={(event) => {
                setView({ store: event.target.value });
              }}
            >
              {rooftops.map((r) => (
                <option key={r.id} value={r.id}>
                  {r.name}
                </option>
              ))}
            </Select>
          </Field>
        </div>
      ) : (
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
      )}
      {mode === "dealerOwned" && store !== undefined && storeBrandUnits(ready.tracks).includes(store) && (
        <p className={styles.line}>
          {storeName(store)} has its own texting registration. Setting that up in a dealer's own Twilio account is not done here: ask engineering.
          Problems the regular check finds with a separately registered store's setup are not shown here either.
        </p>
      )}
      <WizardLayout
        ready={ready}
        mode={mode}
        label="Texting setup steps"
        current={selected.definition.id}
        onSelect={select}
        onSelectUnit={(track, rooftopId, stepId) => {
          if (track === "SmsBrand") setView({ brand: rooftopId, step: stepId });
          else if (rooftopId !== null) setView({ store: rooftopId, step: stepId });
        }}
        groups={[
          { label: brand === null ? `Brand: ${tenant.name} (whole group)` : `Brand: ${brandName} (registered separately)`, steps: shown.brand.map(railStep) },
          ...(store === undefined || shown.store.length === 0
            ? []
            : [
                {
                  label: `Store: ${storeName(store)} (texts under ${brandUnitOf(ready.tracks, store) === null ? "the group's registration" : "its own registration"})`,
                  steps: shown.store.map(railStep),
                },
              ]),
        ]}
      >
        {mode === "dealerOwned" && <DriftBanners drifts={driftsOf(ready.tracks, ready.connections, null)} />}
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
          }, mode)}
        </div>
      </WizardLayout>
    </div>
  );
}
