import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, type ReactNode } from "react";
import { Link, useSearchParams } from "react-router";
import { ApiError } from "../../../api/problem";
import { systemNow } from "../../../app/clock";
import { paths, wizardParams } from "../../../app/paths";
import { Banner, ErrorState, Field, Select, Spinner } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { useDealer, useDealerTenantId } from "../../dealers/useDealer";
import type { Entitlement } from "../../limits/limitRows";
import { entitlementsKey } from "../../limits/useContractLimits";
import styles from "../Onboarding.module.css";
import { useOptionalActionStore } from "../actionStore";
import { channelIncluded, isDealerOwned, stepKey, unitKey, wizardSteps, type WizardStepState } from "../onboardingModel";
import { firstIncomplete } from "../onboardingStatus";
import { ReasonChannel } from "../reasonChannel";
import type { AccountMode } from "../stepCatalog";
import { DriftBanners } from "../texting/own/DriftBanner";
import type { Connection, TrackView } from "../types";
import { useOnboarding } from "../useOnboarding";
import { useWizardStep } from "../useWizardStep";
import { WizardLayout, type WizardStep } from "../WizardLayout";
import { DomainLiveStep } from "./DomainLiveStep";
import { DomainRequestStep } from "./DomainRequestStep";
import { DomainVerifyStep } from "./DomainVerifyStep";
import { accountConnected, anyDomainInUse, checkOfRequestedDomain, domainInUse, domainTrackOf, requestedDomain, verifyStepKey } from "./emailState";
import { GoLiveStep } from "./GoLiveStep";
import { SendingDomainStep } from "./managed/SendingDomainStep";
import { SubuserStep } from "./managed/SubuserStep";
import { ConnectStep } from "./own/ConnectStep";
import { emailDriftsOf } from "./own/drift";
import { OwnEmailAccountStep } from "./own/OwnEmailAccountStep";
import { OwnEmailKeysStep } from "./own/OwnEmailKeysStep";
import type { EmailStepProps } from "./stepProps";
import { TestEmailStep } from "./TestEmailStep";

export interface EmailWizardPageProps {
  /** The clock (tests fix it; the app leaves it out). */
  now?: (() => Date) | undefined;
}

const retryable = (error: unknown) => !(error instanceof ApiError) || error.status >= 500;
const accountIds = ["own-email-account", "own-email-keys", "own-connect"];
/** Outside a dealer's page (no action store) nothing was checked here. */
const noChecks = () => false;

/** The step component for an email step. */
function stepComponent(props: EmailStepProps): ReactNode {
  const id = props.step.definition.id;
  if (id.endsWith("-domain-requested")) return <DomainRequestStep {...props} />;
  if (id.endsWith("-domain-verified")) return <DomainVerifyStep {...props} />;
  if (id.endsWith("-domain-live")) return <DomainLiveStep {...props} />;
  switch (id) {
    case "subuser":
      return <SubuserStep {...props} />;
    case "subdomain":
      return <SendingDomainStep {...props} />;
    case "own-email-account":
      return <OwnEmailAccountStep {...props} />;
    case "own-email-keys":
      return <OwnEmailKeysStep {...props} />;
    case "own-connect":
      return <ConnectStep {...props} />;
    case "test-send":
      return <TestEmailStep {...props} />;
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
 * The Email tab of a dealer's page (inside `DealerLayout`): the onboarding wizard for email. Email not in the contract: a notice
 * linking to Contract limits, and no steps. The mode is the server's rule (`isDealerOwned("Email")`: the connections, else the
 * contract limit):
 * - managed (DealerDynamo's SendGrid account): SendGrid account, Sending domain, Test email, Go live; then, optional, the dealer's own
 *   domain for the whole group or one store (chosen above the rail): request it, verify it, in use.
 * - bring-your-own (the dealer's own SendGrid account): SendGrid account, Keys, Connect account; the own domain (at least one is
 *   needed); then Test email and Go live, whose checklist shows the four conditions and each store's state. Drift banners above the step.
 * One panel at a time; the domain's unit (`?store=`, none for the whole group) and the step are in the address (`paths.dealerEmail`),
 * the first required step not done when none is given. A Closed dealer's wizard is read-only. Headings start at h3; the tab never
 * moves focus on arrival. Codes are worded for email (`ReasonChannel`).
 */
export function EmailWizardPage({ now = systemNow }: EmailWizardPageProps) {
  const tenantId = useDealerTenantId();
  const { tenant, isClosed, rooftops } = useDealer(tenantId);
  const checkedDomain = useOptionalActionStore()?.checkedDomain ?? noChecks;
  const [searchParams, setSearchParams] = useSearchParams();
  const askedStore = searchParams.get(wizardParams.store);
  const domainUnit = rooftops.find((r) => r.id.toLowerCase() === askedStore?.toLowerCase())?.id ?? null;
  // A `?store=` that is not one of this dealer's stores is dropped from the address (the dealer's own domain is shown).
  const unknownStore = askedStore !== null && domainUnit === null && rooftops.length > 0;
  useEffect(() => {
    if (!unknownStore) return;
    setSearchParams(
      (previous) => {
        const params = new URLSearchParams(previous);
        params.delete(wizardParams.store);
        return params;
      },
      { replace: true },
    );
  }, [unknownStore, setSearchParams]);
  const allSteps = useCallback(
    (tracks: readonly TrackView[], connections: readonly Connection[], when: Date, mode: AccountMode) => {
      const group = wizardSteps(tracks, connections, "EmailGroup", null, when, mode);
      // The verify step of a domain requested after its last check is not that check's: it reads Not started until checked (here,
      // in this session, or as the server's row shows).
      const requestedNow = requestedDomain(tracks, domainUnit);
      const checkedHere = requestedNow !== undefined && checkedDomain(verifyStepKey(domainUnit), requestedNow);
      const domain = wizardSteps(tracks, connections, domainTrackOf(domainUnit), domainUnit, when, mode).map((s) =>
        s.definition.serverStep === "domain-verified" && s.status.state !== "notStarted" && checkOfRequestedDomain(tracks, domainUnit, checkedHere) === undefined
          ? { ...s, status: { state: "notStarted" as const, words: "Not started", polls: false as const } }
          : s,
      );
      return {
        account: mode === "dealerOwned" ? group.filter((s) => accountIds.includes(s.definition.id)) : group,
        domain,
        live: mode === "dealerOwned" ? group.filter((s) => !accountIds.includes(s.definition.id)) : [],
      };
    },
    [domainUnit, checkedDomain],
  );
  const queryClient = useQueryClient();
  const onboarding = useOnboarding(tenantId, {
    now,
    watch: (tracks, connections, when) => {
      const limits = queryClient.getQueryData<Entitlement[]>(entitlementsKey(tenantId)) ?? [];
      const shown = allSteps(tracks, connections, when, isDealerOwned("Email", connections, limits, now()) ? "dealerOwned" : "managed");
      return [...shown.account, ...shown.domain, ...shown.live].map((s) => s.status);
    },
  });
  const { ready } = onboarding;
  const mode: AccountMode = ready !== undefined && isDealerOwned("Email", ready.connections, ready.entitlements, now()) ? "dealerOwned" : "managed";
  const shown = ready === undefined ? { account: [], domain: [], live: [] } : allSteps(ready.tracks, ready.connections, ready.serverNow(), mode);
  const steps = mode === "dealerOwned" ? [...shown.account, ...shown.domain, ...shown.live] : [...shown.account, ...shown.domain];
  const storeIds = rooftops.map((r) => r.id);
  const required =
    ready === undefined
      ? []
      : mode === "dealerOwned"
        ? [...shown.account, ...(anyDomainInUse(ready.tracks, storeIds) ? [] : shown.domain), ...shown.live]
        : shown.account;
  const { current, select } = useWizardStep(
    steps.map((s) => s.definition.id),
    ready === undefined ? undefined : (firstIncomplete(required) ?? steps[0])?.definition.id,
  );

  if (tenant === undefined) return null;
  const failed = [onboarding.overview, onboarding.connections, onboarding.entitlements].find((q) => q.isError && q.data === undefined)?.error;
  if (ready === undefined) {
    if (failed !== undefined) {
      const forbidden = failed instanceof ApiError && failed.status === 403;
      return (
        <ErrorState
          headingLevel={3}
          title="The email setup could not be loaded."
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
        <Spinner label="Loading the email setup" />
      </div>
    );
  }

  const closedLine = isClosed && <p className={styles.line}>This dealer is closed, so nothing on this tab can be changed.</p>;
  const at = now();
  const included = channelIncluded("Email", ready.entitlements, null, at) || rooftops.some((r) => channelIncluded("Email", ready.entitlements, r.id, at));
  if (!included) {
    return (
      <div className={styles.page}>
        {closedLine}
        <p className={styles.line}>Email is not in this dealer's contract, so there is nothing to set up yet.</p>
        <p className={styles.line}>
          <Link to={paths.dealerLimits(tenantId)}>Add email in Contract limits</Link>
        </p>
      </div>
    );
  }
  const selected = steps.find((s) => s.definition.id === current) ?? steps[0];
  if (selected === undefined) return null;
  const storeName = (id: string | null) => (id === null ? tenant.name : (rooftops.find((r) => r.id === id)?.name ?? "the store"));
  const domainLabel = domainUnit === null ? `the dealer's domain (${tenant.name}, whole group)` : `${storeName(domainUnit)}'s own domain`;
  const groupStatus = (id: string) => [...shown.account, ...shown.live].find((s) => s.definition.id === id);
  // Why a step cannot run yet: the steps before it in its own run; an own domain needs the dealer's email account set up first.
  const blockedFor = (step: WizardStepState): string | undefined => {
    const id = step.definition.id;
    if (step.definition.track === "EmailGroup") {
      if (mode === "dealerOwned" && id === "test-send") return accountConnected(ready.tracks) ? undefined : "Connect account";
      const index = shown.account.indexOf(step);
      return index < 0 ? undefined : blockedBy(shown.account, index);
    }
    if (id.endsWith("-domain-requested")) {
      const first = groupStatus(mode === "dealerOwned" ? "own-connect" : "subdomain");
      return first === undefined || first.status.state === "done" ? undefined : first.definition.title;
    }
    if (id.endsWith("-domain-verified")) return blockedBy(shown.domain, shown.domain.indexOf(step));
    return undefined;
  };
  const setView = (next: { store?: string | null; step?: string }) => {
    setSearchParams((previous) => {
      const params = new URLSearchParams(previous);
      if (next.store !== undefined) {
        if (next.store === null) params.delete(wizardParams.store);
        else params.set(wizardParams.store, next.store);
      }
      if (next.step !== undefined) params.set(wizardParams.step, next.step);
      return params;
    });
  };
  const refreshWarning =
    onboarding.refreshProblem === undefined
      ? undefined
      : onboarding.refreshProblem === "forbidden"
        ? "You no longer have access to this dealer's setup, so what is shown may be out of date."
        : "The email setup could not be refreshed, so what is shown may be out of date.";
  const unitWords = (id: string | null) => {
    const name = id === null ? `The whole group (the dealer's domain)` : storeName(id);
    const domain = requestedDomain(ready.tracks, id);
    return domainInUse(ready.tracks, id) ? `${name}: ${domain ?? "domain"} in use` : domain !== undefined ? `${name}: ${domain} requested` : name;
  };

  return (
    <ReasonChannel.Provider value="Email">
      <div className={styles.page}>
        <p className={styles.line}>
          {mode === "dealerOwned"
            ? `Set up email for ${tenant.name} in the dealer's own SendGrid account (bring-your-own). Email is sent only from the dealer's own domains. Each step says what it does and who or what completes it.`
            : `Set up email for ${tenant.name} in DealerDynamo's own SendGrid account. Each step says what it does and who or what completes it.`}
        </p>
        {closedLine}
        <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden} data-testid="email-announcer">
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
        <div className={styles.selectors}>
          <Field
            label="Own domain for"
            help={
              mode === "dealerOwned"
                ? "At least one domain is needed: the dealer's domain covers every store; a store's own domain covers that store."
                : "Optional. The whole group or one store can send from the dealer's own domain instead of DealerDynamo's."
            }
          >
            <Select
              value={domainUnit ?? ""}
              className={styles.selector}
              onChange={(event) => {
                const next = event.target.value === "" ? null : event.target.value;
                // The same domain step for the other unit: a store's step and the dealer's are the same step of their own track.
                const shownId = selected.definition.id;
                const step = shownId.startsWith("store-domain-")
                  ? next === null
                    ? shownId.replace("store-domain-", "group-domain-")
                    : undefined
                  : shownId.startsWith("group-domain-") && next !== null
                    ? shownId.replace("group-domain-", "store-domain-")
                    : undefined;
                setView({ store: next, ...(step === undefined ? {} : { step }) });
              }}
            >
              <option value="">{unitWords(null)}</option>
              {rooftops.map((r) => (
                <option key={r.id} value={r.id}>
                  {unitWords(r.id)}
                </option>
              ))}
            </Select>
          </Field>
        </div>
        <WizardLayout
          ready={ready}
          mode={mode}
          label="Email setup steps"
          current={selected.definition.id}
          onSelect={select}
          onSelectUnit={(track, rooftopId, stepId) => {
            if (track === "EmailGroupDomain") setView({ store: null, step: stepId });
            else if (track === "EmailRooftopDomain" && rooftopId !== null) setView({ store: rooftopId, step: stepId });
          }}
          groups={[
            { label: mode === "dealerOwned" ? `Account: ${tenant.name}` : `Email: ${tenant.name} (whole group)`, steps: shown.account.map(railStep) },
            { label: `${mode === "dealerOwned" ? "Own domain (at least one is needed)" : "Own domain (optional)"}: ${domainLabel}`, steps: shown.domain.map(railStep) },
            ...(mode === "dealerOwned" ? [{ label: `Go live: ${tenant.name} (whole group)`, steps: shown.live.map(railStep) }] : []),
          ]}
        >
          {mode === "dealerOwned" && <DriftBanners track="EmailGroup" drifts={emailDriftsOf(ready.tracks, ready.connections)} />}
          <div key={stepKey(selected.definition.track, selected.rooftopId, selected.definition.id)}>
            {stepComponent({
              tenantId,
              dealerName: tenant.name,
              step: selected,
              ready,
              onRefresh: onboarding.refetch,
              readOnly: isClosed,
              suspended: tenant.status === "Suspended",
              unitName: storeName(selected.rooftopId),
              blockedBy: blockedFor(selected),
              mode,
              stores: rooftops,
            })}
          </div>
        </WizardLayout>
      </div>
    </ReasonChannel.Provider>
  );
}
