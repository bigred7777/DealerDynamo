import { focusManager } from "@tanstack/react-query";
import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { HttpResponse } from "msw";
import { useState } from "react";
import { Link, useSearchParams } from "react-router";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { paths, routePatterns } from "../../app/paths";
import { routes } from "../../app/routes";
import { BackButton } from "../../test/BackButton";
import { fakeAccountServer } from "../../test/fakeAccount";
import { connection, fakeLimits } from "../../test/fixtures/limits";
import { fakeSettings } from "../../test/fixtures/settings";
import { fakeOnboarding, type FakeOnboardingOptions, type StepRowFixture } from "../../test/fixtures/onboarding";
import { fakeDealer, fakeRooftopId, fakeServerNow, fakeTenantId, tenantDetail } from "../../test/fixtures/tenants";
import { markSessionEnded, markSessionStarted } from "../../api/queryClient";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { renderWithProviders } from "../../test/render";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { appSettled } from "../../test/settled";
import { DealerLayout } from "../dealers/DealerLayout";
import { useDealer, useDealerTenantId } from "../dealers/useDealer";
import { ActionOutcome } from "./ActionOutcome";
import { ConfirmActionDialog } from "./ConfirmActionDialog";
import { stepKey, unitKey, wizardSteps, type WizardStepState } from "./onboardingModel";
import { fastPollMs, firstIncomplete, slowPollMs } from "./onboardingStatus";
import { describeStepError } from "./onboardingReasons";
import { SetStepDialog } from "./SetStepDialog";
import { onboardingTabs } from "./stepCatalog";
import { StepPanel } from "./StepPanel";
import type { Connection, TrackView } from "./types";
import { connectionsKey, useOnboarding, type OnboardingReady } from "./useOnboarding";
import { rereadTimeoutMs, useProvisioningAction } from "./useProvisioningAction";
import { useWizardStep } from "./useWizardStep";
import { WizardLayout } from "./WizardLayout";

const tenantId = fakeTenantId(41);
const otherTenantId = fakeTenantId(42);
const north = fakeRooftopId(1);
const south = fakeRooftopId(2);
const rooftops = [
  { id: north, name: "Example North Store" },
  { id: south, name: "Example South Store" },
];
const at = (minutesAgo: number) => new Date(fakeServerNow.getTime() - minutesAgo * 60_000).toISOString();

type ActionPath = "sms/subaccount" | "sms/business-profile" | "sms/brand" | "sms/messaging-service" | "sms/number";
const actions: Partial<Record<string, ActionPath>> = {
  subaccount: "sms/subaccount",
  "business-profile": "sms/business-profile",
  brand: "sms/brand",
  "messaging-service": "sms/messaging-service",
  number: "sms/number",
};

/** What the test steps' `onAnswer` does (a test may make it throw); reset after each test. */
let answerHook: ((outcome: unknown) => void) | undefined;

/** One step's panel with its own action helper (the rule: one per step component). It passes every control on purpose. */
function TestStep({ step, ready, onRefresh, readOnly }: { step: WizardStepState; ready: OnboardingReady; onRefresh: () => unknown; readOnly: boolean }) {
  const id = useDealerTenantId();
  const [confirming, setConfirming] = useState(false);
  const path = actions[step.definition.id];
  const action = useProvisioningAction({
    tenantId: id,
    owner: {
      key: stepKey(step.definition.track, step.rooftopId, step.definition.id),
      title: step.definition.title,
      track: step.definition.track,
      rooftopId: step.rooftopId,
      serverStep: step.definition.source === "step" ? step.definition.serverStep : null,
    },
    send: (api, which: ActionPath) => {
      const request = { params: { path: { tenantId: id } } };
      switch (which) {
        case "sms/subaccount":
          return api.POST("/ops/tenants/{tenantId}/onboarding/sms/subaccount", { ...request, body: { rooftopId: step.rooftopId } });
        case "sms/business-profile":
          return api.POST("/ops/tenants/{tenantId}/onboarding/sms/business-profile", { ...request, body: { rooftopId: step.rooftopId, address: null, contact: null } });
        case "sms/brand":
          return api.POST("/ops/tenants/{tenantId}/onboarding/sms/brand", { ...request, body: { rooftopId: step.rooftopId } });
        case "sms/messaging-service":
          return api.POST("/ops/tenants/{tenantId}/onboarding/sms/messaging-service", { ...request, body: { rooftopId: step.rooftopId } });
        case "sms/number":
          return api.POST("/ops/tenants/{tenantId}/onboarding/sms/number", { ...request, body: { rooftopId: step.rooftopId } });
      }
    },
    alsoRefresh: [connectionsKey(id)],
    onAnswer: (outcome) => {
      answerHook?.(outcome);
    },
  });
  const start = () => {
    if (path === undefined) return;
    const serverName = step.definition.serverStep;
    const alreadyUnderWay =
      step.definition.source !== "step" || serverName === null
        ? undefined
        : (tracks: readonly TrackView[]) => {
            const latest = tracks.find((t) => t.track === step.definition.track)?.units.find((u) => u.rooftopId === step.rooftopId)?.steps.find((x) => x.step === serverName);
            return latest?.status === "WaitingOnProvider" || latest?.status === "Done";
          };
    void action.run(path, { alreadyUnderWay }).then(() => {
      setConfirming(false);
    });
  };
  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        step.status.state === "done"
          ? undefined
          : () => {
              if (step.definition.id === "brand") setConfirming(true);
              else start();
            }
      }
      runLabel={`Run ${step.definition.title.toLowerCase()}`}
      runBusy={action.busy}
      manual={{ tenantId: id, confirmation: <p>It means the check is done.</p> }}
      outcome={
        <ActionOutcome
          outcome={action.outcome}
          owner={{ track: step.definition.track, rooftopId: step.rooftopId, view: step.view }}
          onShown={action.shown}
          tracks={onboardingTabs.texting}
          doneText={`${step.definition.title} ran.`}
          onReload={() => {
            void onRefresh();
          }}
        />
      }
    >
      <label>
        Notes for this step <input name="notes" />
      </label>
      {confirming && (
        <ConfirmActionDialog
          title="Register the brand with the carriers?"
          confirmLabel="Register the brand"
          tone="danger"
          busy={action.busy}
          onClose={() => {
            setConfirming(false);
          }}
          onConfirm={start}
        >
          <p>This registers the brand with the carriers' registry. It cannot be withdrawn here.</p>
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}

/**
 * A minimal wizard page built only from the framework (the real texting page comes later): the group's brand steps, then one
 * store's steps, with a button to show the other store.
 */
function TestWizardPage({ now }: { now: () => Date }) {
  const id = useDealerTenantId();
  const { tenant, isClosed } = useDealer(id);
  const [store, setStore] = useState(north);
  const [searchParams, setSearchParams] = useSearchParams();
  const brand = searchParams.get("brand");
  const steps = (tracks: readonly TrackView[], connections: readonly Connection[], when: Date): WizardStepState[] => [
    ...wizardSteps(tracks, connections, "SmsBrand", brand, when, "managed"),
    ...wizardSteps(tracks, connections, "SmsRooftop", store, when, "managed"),
  ];
  const onboarding = useOnboarding(id, { now, watch: (tracks, connections, when) => steps(tracks, connections, when).map((s) => s.status) });
  const ready = onboarding.ready;
  const all = ready === undefined ? [] : steps(ready.tracks, ready.connections, ready.serverNow());
  const { current, select } = useWizardStep(
    all.map((s) => s.definition.id),
    ready === undefined ? undefined : (firstIncomplete(all)?.definition.id ?? all[0]?.definition.id),
  );
  if (tenant === undefined || ready === undefined) return <p>Loading</p>;
  const selected = all.find((s) => s.definition.id === current) ?? all[0];
  if (selected === undefined) return null;
  const rail = (list: WizardStepState[]) =>
    list.map((s) => ({ id: s.definition.id, unitKey: unitKey(s.definition.track, s.rooftopId), title: s.definition.title, status: s.status }));
  return (
    <>
      <Link to={paths.dealerLimits(id)}>Test limits link</Link>
      <Link to={paths.dealerTexting(otherTenantId, { step: "business-profile" })}>Test other dealer</Link>
      <button
        type="button"
        onClick={() => {
          setStore(store === north ? south : north);
        }}
      >
        Test show the other store
      </button>
      {onboarding.refreshProblem !== undefined && <p role="status">The setup could not be refreshed.</p>}
      <WizardLayout
        ready={ready}
        label="Texting setup steps"
        current={selected.definition.id}
        onSelect={select}
        onSelectUnit={(track, rooftopId, stepId) => {
          if (track === "SmsBrand") setSearchParams({ ...(rooftopId === null ? {} : { brand: rooftopId }), step: stepId });
        }}
        groups={[
          { label: `Brand: ${brand === null ? "Whole group" : "Example North Store"}`, steps: rail(all.slice(0, 7)) },
          { label: `Store: ${store === north ? "Example North Store" : "Example South Store"}`, steps: rail(all.slice(7)) },
        ]}
      >
        <TestStep key={stepKey(selected.definition.track, selected.rooftopId, selected.definition.id)} step={selected} ready={ready} onRefresh={onboarding.refetch} readOnly={isClosed} />
      </WizardLayout>
    </>
  );
}

/** Steps done up to and including `upTo` of the group's brand (the profile saved, the Twilio account made). */
function doneUpTo(upTo: string): Pick<FakeOnboardingOptions, "rows" | "profiles" | "connections"> {
  const order = ["business-profile", "brand", "campaign", "messaging-service", "carrier-optout"];
  const rows: StepRowFixture[] = order
    .slice(0, order.indexOf(upTo) + 1)
    .map((step) => ({ track: "SmsBrand", step, status: "Done", updatedAt: at(600), providerRef: `test-${step}` }));
  return { rows, profiles: [null], connections: [connection("Sms", { config: { subaccountSid: "test-subaccount-1" } })] };
}

function withRow(options: Pick<FakeOnboardingOptions, "rows" | "profiles" | "connections">, ...rows: StepRowFixture[]) {
  return { ...options, rows: [...(options.rows ?? []), ...rows] };
}

interface OpenOptions {
  path?: string;
  status?: "Active" | "Closed";
  now?: () => Date;
}

async function open(options: Partial<FakeOnboardingOptions> = {}, { path = paths.dealerTexting(tenantId), status = "Active", now = () => fakeServerNow }: OpenOptions = {}) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...fakeLimits(tenantId).handlers); // the Contract limits tab, for tests that start there
  server.use(...fakeDealer(tenantDetail({ id: tenantId, name: "Birch Fictional Motors", status, rooftops: rooftops.map((r) => ({ ...r, timeZone: "Eastern Standard Time" })) })).handlers);
  const fake = fakeOnboarding(tenantId, { rooftops, ...options });
  server.use(...fake.handlers);
  const app = renderApp(path, <BackButton />, {
    routes: withRouteElement(
      withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
      `${routePatterns.dealer}/texting`,
      <TestWizardPage now={now} />,
    ),
  });
  if (path.includes("/texting")) await screen.findByRole("navigation", { name: "Texting setup steps" });
  return { app, fake, user: userEvent.setup() };
}

const rail = () => screen.getByRole("navigation", { name: "Texting setup steps" });
const railButton = (name: RegExp) => within(rail()).getByRole("button", { name });
const panel = () => screen.getByRole("region", { name: /^Step \d+:/ });
const next = () => within(panel()).getByRole("button", { name: /^Next:/ });
const announcer = () => screen.getByTestId("wizard-announcer");
/** Waits until the onboarding has been read `count` times (a read count changes nothing on the page), then checks it is exactly that. */
async function readsReach(fake: { reads: () => number }, count: number) {
  await vi.waitFor(
    () => {
      expect(fake.reads()).toBe(count);
    },
    { timeout: 2000 },
  );
}

async function tick(ms: number) {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms);
  });
}

afterEach(() => {
  answerHook = undefined;
  vi.useRealTimers();
  focusManager.setFocused(undefined);
});

describe("onboarding wizard framework", () => {
  it("Selects_the_first_incomplete_step_and_keeps_it_in_the_url", async () => {
    const { app, user } = await open(doneUpTo("business-profile"));
    expect(await screen.findByRole("heading", { level: 3, name: "Step 4: Register brand" })).toBeInTheDocument();
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerTexting(tenantId, { step: "brand" }));
    });
    // The rail: every step with its number and status in words.
    expect(railButton(/^1\. Business details, Done$/)).toBeInTheDocument();
    expect(railButton(/^4\. Register brand, Not started$/)).toHaveAttribute("aria-current", "step");
    expect(within(rail()).getByRole("list", { name: "Store: Example North Store" })).toBeInTheDocument();
    // Choosing a step is a history entry, and its heading takes focus; choosing the step shown adds nothing.
    await user.click(railButton(/^2\. Twilio account/));
    const heading = await screen.findByRole("heading", { level: 3, name: "Step 2: Twilio account" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(app.location()).toBe(paths.dealerTexting(tenantId, { step: "subaccount" }));
    const shown = app.locations.length;
    await user.click(railButton(/^2\. Twilio account/));
    expect(app.locations).toHaveLength(shown);
    await user.click(screen.getByRole("button", { name: "Test back" }));
    expect(await screen.findByRole("heading", { level: 3, name: "Step 4: Register brand" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("The_fallback_step_replaces_the_address_and_adds_no_history_entry", async () => {
    const { app, user } = await open(doneUpTo("business-profile"), { path: paths.dealerLimits(tenantId) });
    await user.click(await screen.findByRole("link", { name: "Texting" }));
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerTexting(tenantId, { step: "brand" }));
    });
    // Back leaves the tab: the step was written in place, not pushed over the address without it.
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerLimits(tenantId));
    });
  });

  it("Unknown_step_in_the_address_falls_back_to_the_first_incomplete", async () => {
    const { app } = await open(doneUpTo("brand"), { path: paths.dealerTexting(tenantId, { step: "no-such-step" }) });
    expect(await screen.findByRole("heading", { level: 3, name: "Step 5: Campaign" })).toBeInTheDocument();
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerTexting(tenantId, { step: "campaign" }));
    });
  });

  it("Next_is_disabled_until_the_server_says_done", async () => {
    const { user } = await open(doneUpTo("business-profile"), { path: paths.dealerTexting(tenantId, { step: "messaging-service" }) });
    expect(next()).toBeDisabled();
    expect(next()).toHaveAccessibleName("Next: Carrier opt-out");
    expect(next()).toHaveAccessibleDescription("Next is available once this step is done.");
    // A Done step: Next goes on, and the next heading takes focus.
    await user.click(railButton(/^3\. Register business/));
    await screen.findByRole("heading", { level: 3, name: "Step 3: Register business" });
    expect(next()).toBeEnabled();
    await user.click(next());
    const heading = await screen.findByRole("heading", { level: 3, name: "Step 4: Register brand" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    // The last step of the rail has no Next.
    await user.click(railButton(/^10\. Go live/));
    await screen.findByRole("heading", { level: 3, name: "Step 10: Go live" });
    expect(within(panel()).queryByRole("button", { name: /^Next:/ })).not.toBeInTheDocument();
  });

  it("Failed_step_shows_reason_and_remedy_and_blocks_next", async () => {
    const { fake, user } = await open(withRow(doneUpTo("business-profile"), { track: "SmsBrand", step: "brand", status: "ActionRequired", lastError: "brand-failed:30794" }), {
      path: paths.dealerTexting(tenantId, { step: "brand" }),
    });
    const box = panel();
    expect(within(box).getByText("Needs attention", { exact: false })).toBeInTheDocument();
    expect(within(box).getByText("The carriers' registry rejected the brand.")).toBeInTheDocument();
    expect(within(box).getByText(/Check the business details and company type/)).toBeInTheDocument();
    expect(within(box).getByText("Code for support: brand-failed:30794")).toBeInTheDocument();
    expect(within(box).getByText("Provider's code: 30794")).toBeInTheDocument();
    expect(next()).toBeDisabled();
    expect(await axe(document.body)).toHaveNoViolations();

    // The status changes under the panel (another rejection): the new reason shows, the panel stays and keeps what was typed.
    await user.type(within(box).getByRole("textbox", { name: "Notes for this step" }), "typed before");
    fake.setStep({ track: "SmsBrand", step: "brand", status: "ActionRequired", lastError: "trust-hub-noncompliant" });
    act(() => {
      focusManager.setFocused(false);
    });
    act(() => {
      focusManager.setFocused(true);
    });
    expect(await within(box).findByText("Twilio's check found the business details incomplete or inconsistent.")).toBeInTheDocument();
    expect(panel()).toBe(box);
    expect(within(box).getByRole("textbox", { name: "Notes for this step" })).toHaveValue("typed before");
    expect(next()).toBeDisabled();
  });

  it("Failed_status_from_staff_shows_failed_words", async () => {
    await open(withRow(doneUpTo("messaging-service"), { track: "SmsBrand", step: "carrier-optout", status: "Failed" }), {
      path: paths.dealerTexting(tenantId, { step: "carrier-optout" }),
    });
    expect(within(panel()).getByText("Staff marked this step as failed.")).toBeInTheDocument();
    expect(railButton(/^7\. Carrier opt-out, Failed$/)).toBeInTheDocument();
    expect(next()).toBeDisabled();
  });

  it("Provisioned_steps_have_no_mark_done_control", async () => {
    // The page passes "Mark as done" options and an action for every step: the framework decides.
    const { user } = await open(withRow(doneUpTo("business-profile"), { track: "SmsBrand", step: "brand", status: "WaitingOnProvider", updatedAt: at(30) }));
    for (const name of [
      /^1\. Business details/,
      /^2\. Twilio account/,
      /^3\. Register business/,
      /^4\. Register brand/,
      /^5\. Campaign/,
      /^6\. Messaging service/,
      /^8\. Phone number/,
      /^9\. Test text/,
    ]) {
      await user.click(railButton(name));
      await waitFor(() => {
        expect(railButton(name)).toHaveAttribute("aria-current", "step");
      });
      expect(within(panel()).queryByRole("button", { name: /Mark as done/ })).not.toBeInTheDocument();
      expect(within(panel()).getByText(/^(Done when|Marked as done)/)).toBeInTheDocument();
    }
    // The waiting step has no action either, although the page offers one.
    await user.click(railButton(/^4\. Register brand/));
    await waitFor(() => {
      expect(railButton(/^4\. Register brand/)).toHaveAttribute("aria-current", "step");
    });
    expect(within(panel()).queryByRole("button", { name: /^Run/ })).not.toBeInTheDocument();
    // Manual steps do have it.
    await user.click(railButton(/^7\. Carrier opt-out/));
    expect(await within(panel()).findByRole("button", { name: "Mark as done" })).toBeInTheDocument();
  });

  it("The_mark_done_dialog_refuses_a_step_the_server_completes", () => {
    const quiet = vi.spyOn(console, "error").mockImplementation(() => undefined);
    try {
      expect(() =>
        renderWithProviders(
          <SetStepDialog
            tenantId={tenantId}
            track="SmsBrand"
            rooftopId={null}
            step="brand"
            openedWith={undefined}
            target="Done"
            title="Mark brand as done?"
            confirmLabel="Mark as done"
            doneMessage="Done."
            onClose={() => undefined}
            onDone={() => undefined}
          >
            <p>Not allowed.</p>
          </SetStepDialog>,
        ),
      ).toThrow("SmsBrand/brand is not completed by hand: it cannot be marked done.");
    } finally {
      quiet.mockRestore();
    }
  });

  it("Waiting_step_polls_and_offers_refresh_now", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const { fake, user } = await open(withRow(doneUpTo("business-profile"), { track: "SmsBrand", step: "brand", status: "WaitingOnProvider", updatedAt: "2026-12-08T17:30:00Z" }), {
      path: paths.dealerTexting(tenantId, { step: "brand" }),
    });
    const box = panel();
    expect(within(box).getByText(/The carriers' registry is reviewing the brand/)).toBeInTheDocument();
    expect(within(box).getByText("Last changed 8 Dec 2026, 12:30 PM EST")).toBeInTheDocument();
    expect(within(box).getByText("We ask Twilio for the result every 15 minutes.")).toBeInTheDocument();
    // The refresh time is the injected clock's.
    expect(within(box).getByText("This page last refreshed at 10 Dec 2026, 10:00 AM EST.")).toBeInTheDocument();
    expect(within(box).queryByRole("button", { name: /^Run/ })).not.toBeInTheDocument();

    // A waiting step is re-read every 60 seconds, not every 15.
    const reads = fake.reads();
    await tick(fastPollMs);
    expect(fake.reads()).toBe(reads);
    await tick(slowPollMs - fastPollMs);
    await readsReach(fake, reads + 1);

    // "Refresh now" only re-reads: no action is sent.
    await user.click(within(box).getByRole("button", { name: "Refresh now" }));
    await readsReach(fake, reads + 2);
    expect(fake.requests.filter((r) => r.method !== "GET")).toEqual([]);

    // The reconciler approves the brand: the next poll shows it, says it once, and moves nothing.
    await user.type(within(box).getByRole("textbox", { name: "Notes for this step" }), "kept");
    const focused = document.activeElement;
    fake.setStep({ track: "SmsBrand", step: "brand", status: "Done", updatedBy: "onboarding-reconciler" });
    await tick(slowPollMs);
    await waitFor(() => {
      expect(announcer()).toHaveTextContent("Register brand: Done.");
    });
    expect(panel()).toBe(box);
    expect(within(box).getByRole("textbox", { name: "Notes for this step" })).toHaveValue("kept");
    expect(document.activeElement).toBe(focused);
    expect(next()).toBeEnabled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Polling_stops_when_nothing_is_in_progress_and_when_hidden", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const { fake } = await open(withRow(doneUpTo("business-profile"), { track: "SmsBrand", step: "brand", status: "InProgress", updatedAt: at(1) }), {
      path: paths.dealerTexting(tenantId, { step: "brand" }),
    });
    expect(within(panel()).getByText("This step is running now. This page refreshes by itself.")).toBeInTheDocument();
    // Running: every 15 seconds.
    let reads = fake.reads();
    await tick(fastPollMs);
    await readsReach(fake, reads + 1);

    // Hidden: no polls; back: one catch-up read.
    act(() => {
      focusManager.setFocused(false);
    });
    reads = fake.reads();
    await tick(fastPollMs * 4);
    expect(fake.reads()).toBe(reads);
    act(() => {
      focusManager.setFocused(true);
    });
    await readsReach(fake, reads + 1);

    // It now waits on the provider: every 60 seconds.
    fake.setStep({ track: "SmsBrand", step: "brand", status: "WaitingOnProvider" });
    await tick(fastPollMs);
    await waitFor(() => {
      expect(railButton(/^4\. Register brand, Waiting$/)).toBeInTheDocument();
    });
    reads = fake.reads();
    await tick(fastPollMs * 3);
    expect(fake.reads()).toBe(reads);
    await tick(slowPollMs - fastPollMs * 3);
    await readsReach(fake, reads + 1);

    // It finishes: nothing on screen runs or waits, so polling stops.
    fake.setStep({ track: "SmsBrand", step: "brand", status: "Done" });
    await tick(slowPollMs);
    await waitFor(() => {
      expect(railButton(/^4\. Register brand, Done$/)).toBeInTheDocument();
    });
    reads = fake.reads();
    await tick(slowPollMs * 3);
    expect(fake.reads()).toBe(reads);
  });

  it("Polling_starts_again_after_an_action_leaves_a_step_waiting", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const { fake, user } = await open(doneUpTo("business-profile"), { path: paths.dealerTexting(tenantId, { step: "brand" }) });
    let reads = fake.reads();
    await tick(slowPollMs * 2);
    expect(fake.reads()).toBe(reads);
    await user.click(within(panel()).getByRole("button", { name: "Run register brand" }));
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Register the brand" }));
    await waitFor(() => {
      expect(railButton(/^4\. Register brand, Waiting$/)).toBeInTheDocument();
    });
    reads = fake.reads();
    await tick(slowPollMs);
    await readsReach(fake, reads + 1);
  });

  it("Unfinished_step_says_run_it_again_and_is_not_polled", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const { fake } = await open(
      withRow(doneUpTo("business-profile"), { track: "SmsBrand", step: "brand", status: "InProgress", lastError: "provider-outcome-unknown", updatedAt: at(1) }),
      { path: paths.dealerTexting(tenantId, { step: "brand" }) },
    );
    const box = panel();
    expect(within(box).getByText("This did not finish. Run it again.")).toBeInTheDocument();
    expect(within(box).getByText(/^Reason: /)).toBeInTheDocument();
    expect(within(box).getByText("Code for support: provider-outcome-unknown")).toBeInTheDocument();
    expect(within(box).getByRole("button", { name: "Run register brand" })).toBeInTheDocument();
    const reads = fake.reads();
    await tick(slowPollMs * 2);
    expect(fake.reads()).toBe(reads);
  });

  it("A_failed_poll_is_retried_keeps_the_data_and_clears_on_recovery", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const { fake } = await open(withRow(doneUpTo("business-profile"), { track: "SmsBrand", step: "brand", status: "WaitingOnProvider", updatedAt: at(30) }), {
      path: paths.dealerTexting(tenantId, { step: "brand" }),
    });
    fake.answerWith("", () => problemResponse(500, "server-error", "Something went wrong."));
    const reads = fake.reads();
    await tick(slowPollMs);
    expect(await screen.findByText("The setup could not be refreshed.")).toBeInTheDocument();
    // The app retries a 5xx twice before giving up.
    expect(fake.reads()).toBe(reads + 3);
    expect(screen.getByRole("heading", { level: 3, name: "Step 4: Register brand" })).toBeInTheDocument();
    fake.answerWith("", undefined);
    await tick(slowPollMs);
    await waitFor(() => {
      expect(screen.queryByText("The setup could not be refreshed.")).not.toBeInTheDocument();
    });
  });

  it("Manual_step_can_be_marked_done_with_confirmation", async () => {
    const { fake, user } = await open(withRow(doneUpTo("messaging-service"), { track: "SmsBrand", step: "carrier-optout", status: "ActionRequired" }), {
      path: paths.dealerTexting(tenantId, { step: "carrier-optout" }),
    });
    await user.click(within(panel()).getByRole("button", { name: "Mark as done" }));
    const dialog = await screen.findByRole("dialog", { name: "Mark carrier opt-out as done?" });
    expect(within(dialog).getByText("It means the check is done.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    // A reason is required.
    await user.click(within(dialog).getByRole("button", { name: "Mark as done" }));
    expect(await within(dialog).findByText("Enter a reason.")).toBeInTheDocument();
    expect(fake.requests.filter((r) => r.method === "POST")).toEqual([]);

    // Someone else changes the step meanwhile: 412, the reason stays, Reload pins the new version.
    const before = fake.overview().tracks[0]?.units[0]?.steps.find((s) => s.step === "carrier-optout")?.rowVersion;
    fake.setStep({ track: "SmsBrand", step: "carrier-optout", status: "InProgress" });
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Twilio Support ticket 00000");
    await user.click(within(dialog).getByRole("button", { name: "Mark as done" }));
    expect(await within(dialog).findByText("Someone else changed this step after you opened this window, so nothing was changed.")).toBeInTheDocument();
    expect(fake.requests.at(-1)?.ifMatch).toBe(`"${before ?? ""}"`);
    await user.click(within(dialog).getByRole("button", { name: "Reload" }));
    expect(await within(dialog).findByText("This step is now: In progress. Check that this change is still right.")).toBeInTheDocument();
    expect(within(dialog).getByRole("textbox", { name: /Reason/ })).toHaveValue("Twilio Support ticket 00000");

    await user.click(within(dialog).getByRole("button", { name: "Mark as done" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    const write = fake.requests.filter((r) => r.method === "POST").at(-1);
    expect(write?.path).toBe("sms-brand/carrier-optout");
    expect(write?.body).toEqual({ rooftopId: null, status: "Done", reason: "Twilio Support ticket 00000" });
    expect(write?.ifMatch).not.toBe(`"${before ?? ""}"`);
    // The button is gone once the re-read shows Done: the heading takes focus. The toast says it; the rail does not repeat it.
    const heading = screen.getByRole("heading", { level: 3, name: "Step 7: Carrier opt-out" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(railButton(/^7\. Carrier opt-out, Done$/)).toBeInTheDocument();
    expect(announcer()).not.toHaveTextContent("Carrier opt-out: Done");
    expect(within(await screen.findByRole("region", { name: "Notifications" })).getAllByText("Carrier opt-out marked as done.").length).toBeGreaterThan(0);
  });

  it("Mark_as_done_sends_no_version_for_a_step_without_a_row_and_names_the_step_to_finish_first", async () => {
    const { fake, user } = await open(doneUpTo("business-profile"), { path: paths.dealerTexting(tenantId, { step: "carrier-optout" }) });
    await user.click(within(panel()).getByRole("button", { name: "Mark as done" }));
    const dialog = await screen.findByRole("dialog");
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Checked");
    await user.click(within(dialog).getByRole("button", { name: "Mark as done" }));
    expect(await within(dialog).findByText("An earlier step is not done yet.")).toBeInTheDocument();
    expect(within(dialog).getByText('Finish "Register brand" first.')).toBeInTheDocument();
    expect(fake.requests.filter((r) => r.method === "POST").at(-1)?.ifMatch).toBeNull();
  });

  it("A_failing_answer_callback_never_leaves_the_step_busy", async () => {
    // Fix round 1 (M2): the run records its outcome and releases the step even when the caller's onAnswer throws.
    answerHook = () => {
      throw new Error("callback failed");
    };
    const { fake, user } = await open({ profiles: [null] }, { path: paths.dealerTexting(tenantId, { step: "subaccount" }) });
    await user.click(within(panel()).getByRole("button", { name: "Run twilio account" }));
    expect(await within(panel()).findByText("Twilio account ran.")).toBeInTheDocument();
    await waitFor(() => {
      expect(railButton(/^2\. Twilio account, Done$/)).toBeInTheDocument();
    });
    expect(fake.requests.filter((r) => r.path === "sms/subaccount")).toHaveLength(1);
    // Released: the next step's action can run.
    await user.click(railButton(/^3\. Register business/));
    expect(within(await screen.findByRole("region", { name: "Step 3: Register business" })).getByRole("button", { name: "Run register business" })).not.toHaveAttribute(
      "aria-disabled",
    );
  });

  it("Actions_are_sent_once_and_their_outcomes_explained", async () => {
    const { fake, user } = await open({ profiles: [null] }, { path: paths.dealerTexting(tenantId, { step: "subaccount" }) });
    // Twilio account: one request however often it is pressed; the connection is read again.
    await user.dblClick(within(panel()).getByRole("button", { name: "Run twilio account" }));
    await waitFor(() => {
      expect(railButton(/^2\. Twilio account, Done$/)).toBeInTheDocument();
    });
    expect(fake.requests.filter((r) => r.path === "sms/subaccount")).toHaveLength(1);

    // Another action of the dealer is running: said, and re-read.
    await user.click(railButton(/^3\. Register business/));
    fake.answerWith("sms/business-profile", () => problemResponse(409, "provisioning-failed", "The action could not run.", { reasonCode: "provisioning-busy" }));
    const reads = fake.reads();
    await user.click(await within(panel()).findByRole("button", { name: "Run register business" }));
    expect(await within(panel()).findByText("Another setup step for this dealer was running, so this one did not start.")).toBeInTheDocument();
    expect(fake.reads()).toBeGreaterThan(reads);

    // No answer: not confirmed, never retried.
    fake.answerWith("sms/business-profile", () => HttpResponse.error());
    await user.click(within(panel()).getByRole("button", { name: "Run register business" }));
    expect(await within(panel()).findByText("We could not confirm whether this worked.")).toBeInTheDocument();
    // A 502 with a reason code is a known answer, and the step records it.
    fake.answerWith("sms/business-profile", () =>
      problemResponse(502, "provisioning-failed", "The provider call did not complete.", { reasonCode: "provider-outcome-unknown" }),
    );
    await user.click(within(panel()).getByRole("button", { name: "Run register business" }));
    // Said by the outcome and by the step's own status (which the server recorded); the code for support once (Task 16).
    const unknown = describeStepError("provider-outcome-unknown");
    expect(await within(panel()).findByText("This did not finish. Run it again.")).toBeInTheDocument();
    expect(within(panel()).getByText(`Reason: ${unknown.title}`)).toBeInTheDocument();
    expect(within(panel()).getByText(unknown.title)).toBeInTheDocument();
    expect(within(panel()).getByText(unknown.remedy)).toBeInTheDocument();
    expect(within(panel()).getAllByText("Code for support: provider-outcome-unknown")).toHaveLength(1);
    expect(fake.requests.filter((r) => r.path === "sms/business-profile")).toHaveLength(3);
    // A refusal without a code still says what to do.
    fake.answerWith("sms/business-profile", () => problemResponse(409, "conflict", "The action could not run."));
    await user.click(within(panel()).getByRole("button", { name: "Run register business" }));
    expect(await within(panel()).findByText("The step was refused.")).toBeInTheDocument();
    expect(within(panel()).getByText("Check the step's status, and report it to engineering if it keeps happening.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    // The server's own refusal names the step to finish first, with a way to it.
    fake.answerWith("sms/business-profile", undefined);
    await user.click(railButton(/^4\. Register brand/));
    await user.click(await within(panel()).findByRole("button", { name: "Run register brand" }));
    const confirm = await screen.findByRole("dialog", { name: "Register the brand with the carriers?" });
    await user.click(within(confirm).getByRole("button", { name: "Register the brand" }));
    expect(await within(panel()).findByText('Finish "Register business" first.')).toBeInTheDocument();
  });

  it("Someone_else_got_there_first_so_nothing_is_sent", async () => {
    const { fake, user } = await open(doneUpTo("business-profile"), { path: paths.dealerTexting(tenantId, { step: "brand" }) });
    fake.setStep({ track: "SmsBrand", step: "brand", status: "WaitingOnProvider" });
    await user.click(within(panel()).getByRole("button", { name: "Run register brand" }));
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Register the brand" }));
    expect(await within(panel()).findByText("This was already under way, so nothing new was started.")).toBeInTheDocument();
    expect(fake.requests.filter((r) => r.path === "sms/brand")).toEqual([]);
    expect(railButton(/^4\. Register brand, Waiting$/)).toBeInTheDocument();
  });

  it("A_failed_read_before_sending_sends_nothing", async () => {
    // Final review O-I1: the read just before sending fails (retries included), so whether someone else got there first cannot be
    // told: the action is not sent, and the outcome says the status could not be read.
    const { fake, user } = await open(doneUpTo("business-profile"), { path: paths.dealerTexting(tenantId, { step: "brand" }) });
    fake.answerWith("", () => problemResponse(503, "unavailable", "The service is unavailable."));
    await user.click(within(panel()).getByRole("button", { name: "Run register brand" }));
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Register the brand" }));
    expect(await within(panel()).findByText(describeStepError("onboarding-unread").title)).toBeInTheDocument();
    expect(fake.requests.filter((r) => r.path === "sms/brand")).toEqual([]);
    expect(within(panel()).getByRole("button", { name: "Run register brand" })).not.toHaveAttribute("aria-disabled", "true");
  });

  it("A_read_before_sending_that_does_not_land_in_30_seconds_sends_nothing", async () => {
    // Final review O-m6: the read just before sending is bounded like the re-read after it.
    const { fake } = await open(doneUpTo("business-profile"), { path: paths.dealerTexting(tenantId, { step: "brand" }) });
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"], shouldAdvanceTime: true });
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    fake.answerWith("", () => new Promise<Response>(() => undefined));
    await user.click(within(panel()).getByRole("button", { name: "Run register brand" }));
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Register the brand" }));
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "" && r.method === "GET").length).toBeGreaterThan(0);
    });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(rereadTimeoutMs);
    });
    expect(await within(panel()).findByText(describeStepError("onboarding-unread").title)).toBeInTheDocument();
    expect(fake.requests.filter((r) => r.path === "sms/brand")).toEqual([]);
  });

  it("An_action_is_not_sent_under_a_session_that_began_while_reading_before_it", async () => {
    // Final review F-I1: the session is read at the press; when it ended and another began while the read before sending was held,
    // the action is not sent (it would go out under the new session).
    const { fake, user } = await open(doneUpTo("business-profile"), { path: paths.dealerTexting(tenantId, { step: "brand" }) });
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    fake.answerWith("", async () => {
      await held;
      return HttpResponse.json(fake.overview());
    });
    await user.click(within(panel()).getByRole("button", { name: "Run register brand" }));
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Register the brand" }));
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "" && r.method === "GET").length).toBeGreaterThan(0);
    });
    act(() => {
      markSessionEnded();
      markSessionStarted();
    });
    fake.answerWith("", undefined);
    release();
    await waitFor(() => {
      expect(within(panel()).getByRole("button", { name: "Run register brand" })).not.toHaveAttribute("aria-disabled", "true");
    });
    expect(fake.requests.filter((r) => r.path === "sms/brand")).toEqual([]);
  });

  it("An_action_whose_read_is_cancelled_by_leaving_the_wizard_is_not_sent", async () => {
    // Narrow patch: the wizard unmounts while the read before sending is held; TanStack Query cancels it and puts the old state back.
    const { fake, user } = await open(doneUpTo("business-profile"), { path: paths.dealerTexting(tenantId, { step: "brand" }) });
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    let held = false;
    fake.answerWith("", async () => {
      held = true;
      await gate;
      return HttpResponse.json(fake.overview());
    });
    await user.click(within(panel()).getByRole("button", { name: "Run register brand" }));
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Register the brand" }));
    await vi.waitFor(() => {
      expect(held).toBe(true);
    });
    // The dialog is modal: the link behind it is followed as Back or a keyboard shortcut would leave the page.
    fireEvent.click(screen.getByText("Test limits link"));
    await screen.findByRole("heading", { level: 2, name: "Contract limits" });
    fake.answerWith("", undefined);
    release();
    await appSettled();
    expect(fake.requests.filter((r) => r.path === "sms/brand")).toEqual([]);
  });

  it("A_closed_dealers_wizard_is_never_polled", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const { fake } = await open(withRow(doneUpTo("business-profile"), { track: "SmsBrand", step: "brand", status: "WaitingOnProvider", updatedAt: at(30) }), {
      path: paths.dealerTexting(tenantId, { step: "brand" }),
      status: "Closed",
    });
    const reads = fake.reads();
    await tick(slowPollMs * 3);
    expect(fake.reads()).toBe(reads);
  });

  it("Busy_lasts_until_the_re_read_and_a_second_press_sends_nothing", async () => {
    const { fake, user } = await open(withRow(doneUpTo("business-profile"), { track: "SmsBrand", step: "brand", status: "Done" }), {
      path: paths.dealerTexting(tenantId, { step: "messaging-service" }),
    });
    fake.setStep({ track: "SmsBrand", step: "campaign", status: "Done", providerRef: "test-campaign" });
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    await waitFor(() => {
      expect(within(panel()).getByRole("button", { name: "Run messaging service" })).toBeInTheDocument();
    });
    // The read just before sending passes; the re-read after the action is held.
    let reads = 0;
    fake.answerWith("", async () => {
      reads += 1;
      if (reads > 1) await held;
      return HttpResponse.json(fake.overview());
    });
    const button = within(panel()).getByRole("button", { name: "Run messaging service" });
    await user.click(button);
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "sms/messaging-service")).toHaveLength(1);
    });
    // The action is answered, but the re-read is held: still busy, and another press sends nothing.
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "" && r.method === "GET").length).toBeGreaterThan(0);
    });
    expect(button).toHaveAttribute("aria-disabled", "true");
    await user.click(button);
    expect(fake.requests.filter((r) => r.path === "sms/messaging-service")).toHaveLength(1);
    fake.answerWith("", undefined);
    release();
    await waitFor(() => {
      expect(railButton(/^6\. Messaging service, Done$/)).toBeInTheDocument();
    });
    expect(within(panel()).queryByRole("button", { name: "Run messaging service" })).not.toBeInTheDocument();
  });

  it("A_store_action_blocked_by_a_brand_step_names_it_and_offers_a_way_there", async () => {
    const { user } = await open(doneUpTo("brand"), { path: paths.dealerTexting(tenantId, { step: "number" }) });
    await user.click(within(panel()).getByRole("button", { name: "Run phone number" }));
    expect(await within(panel()).findByText('Finish "Messaging service" first.')).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Go to Messaging service" }));
    const heading = await screen.findByRole("heading", { level: 3, name: "Step 6: Messaging service" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
  });

  it("An_outcome_belongs_to_its_step_and_waits_there_if_the_person_moves_on", async () => {
    const { fake, user } = await open({ profiles: [null], connections: [connection("Sms", { config: { subaccountSid: "test-subaccount-1" } })] }, {
      path: paths.dealerTexting(tenantId, { step: "business-profile" }),
    });
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    fake.answerWith("sms/business-profile", async () => {
      await held;
      return problemResponse(422, "provisioning-failed", "The provider refused the request.", { reasonCode: "trust-hub-noncompliant" });
    });
    await user.click(within(panel()).getByRole("button", { name: "Run register business" }));
    await user.click(railButton(/^2\. Twilio account/));
    const other = await screen.findByRole("region", { name: "Step 2: Twilio account" });
    release();
    await waitFor(() => {
      expect(announcer()).toHaveTextContent("Register business: Twilio's check found the business details incomplete or inconsistent.");
    });
    // Not on the step shown, and focus stays where the person is.
    expect(within(other).queryByText(/Twilio's check found/)).not.toBeInTheDocument();
    const heading = within(other).getByRole("heading", { level: 3 });
    expect(heading).toHaveFocus();
    // Back on its own step it is shown, without taking focus.
    await user.click(railButton(/^3\. Register business/));
    const own = await screen.findByRole("region", { name: "Step 3: Register business" });
    await waitFor(() => {
      expect(within(own).getAllByText(describeStepError("trust-hub-noncompliant").title)).toHaveLength(2);
    });
    // The outcome keeps what to do; the code for support is given once, by the step's status (Task 16).
    expect(within(own).getAllByText(describeStepError("trust-hub-noncompliant").remedy)).toHaveLength(2);
    expect(within(own).getAllByText("Code for support: trust-hub-noncompliant")).toHaveLength(1);
    await waitFor(() => {
      expect(within(own).getByRole("heading", { level: 3 })).toHaveFocus();
    });
  });

  it("Changing_the_store_shown_announces_nothing", async () => {
    const { user } = await open(
      withRow(doneUpTo("messaging-service"), { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done" }),
      { path: paths.dealerTexting(tenantId, { step: "carrier-optout" }) },
    );
    expect(railButton(/^8\. Phone number, Done$/)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Test show the other store" }));
    await waitFor(() => {
      expect(railButton(/^8\. Phone number, Not started$/)).toBeInTheDocument();
    });
    expect(announcer()).toHaveTextContent("");
  });

  it("Go_to_opens_the_blocking_step_in_the_stores_own_brand", async () => {
    const options = withRow(
      doneUpTo("messaging-service"),
      { track: "SmsBrand", rooftopId: north, step: "business-profile", status: "Done" },
      { track: "SmsBrand", rooftopId: north, step: "brand", status: "Done", providerRef: "test-brand-north" },
    );
    const { app, user } = await open({ ...options, profiles: [null, north] }, { path: paths.dealerTexting(tenantId, { step: "number" }) });
    // The rail shows the group's brand; the store texts under its own, whose messaging service is not done.
    expect(within(rail()).getByRole("list", { name: "Brand: Whole group" })).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Run phone number" }));
    expect(await within(panel()).findByText(`Finish "Messaging service" of the store's own registration first.`)).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Go to Messaging service" }));
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerTexting(tenantId, { brand: north, step: "messaging-service" }));
    });
    expect(within(rail()).getByRole("list", { name: "Brand: Example North Store" })).toBeInTheDocument();
    const heading = await screen.findByRole("heading", { level: 3, name: "Step 6: Messaging service" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
  });

  it("A_running_action_keeps_its_busy_state_and_result_across_the_dealers_tabs", async () => {
    server.use(...fakeSettings(tenantId).handlers);
    const { fake, user } = await open({ profiles: [null], connections: [connection("Sms", { config: { subaccountSid: "test-subaccount-1" } })] }, {
      path: paths.dealerTexting(tenantId, { step: "business-profile" }),
    });
    const release = fake.holdActions();
    await user.click(within(panel()).getByRole("button", { name: "Run register business" }));
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "sms/business-profile")).toHaveLength(1);
    });
    // Away and back before it ends: still busy, and a press sends nothing.
    await user.click(screen.getByRole("link", { name: "Settings" }));
    await screen.findByRole("heading", { level: 2, name: "Settings" });
    await user.click(screen.getByRole("link", { name: "Texting" }));
    const again = await within(await screen.findByRole("region", { name: "Step 3: Register business" })).findByRole("button", { name: "Run register business" });
    expect(again).toHaveAttribute("aria-disabled", "true");
    await user.click(again);
    expect(fake.requests.filter((r) => r.path === "sms/business-profile")).toHaveLength(1);
    // Away when it ends: its result waits on its step.
    await user.click(screen.getByRole("link", { name: "Settings" }));
    await screen.findByRole("heading", { level: 2, name: "Settings" });
    release();
    await waitFor(() => {
      expect(fake.overview().tracks[0]?.units[0]?.steps[0]?.status).toBe("WaitingOnProvider");
    });
    // The action's own re-read (a GET of the overview after its POST) has landed before going back.
    await vi.waitFor(() => {
      const post = fake.requests.findIndex((r) => r.path === "sms/business-profile");
      expect(fake.requests.slice(post + 1).some((r) => r.method === "GET" && r.path === "")).toBe(true);
    });
    await user.click(screen.getByRole("link", { name: "Texting" }));
    const box = await screen.findByRole("region", { name: "Step 3: Register business" });
    await waitFor(() => {
      expect(railButton(/^3\. Register business, Waiting$/)).toBeInTheDocument();
    });
    expect(within(box).queryByRole("button", { name: "Run register business" })).not.toBeInTheDocument();
    // Shown on its step, without taking focus (it ended while another tab was shown).
    expect(within(box).getByText("Register business ran.")).toBeInTheDocument();
    expect(within(box).getByText("Register business ran.").closest("[tabindex]")).not.toHaveFocus();
  });

  it("A_dealers_action_outcomes_are_gone_once_another_dealer_is_opened", async () => {
    const { fake, user } = await open({ profiles: [null], connections: [connection("Sms", { config: { subaccountSid: "test-subaccount-1" } })] }, {
      path: paths.dealerTexting(tenantId, { step: "business-profile" }),
    });
    server.use(...fakeDealer(tenantDetail({ id: otherTenantId, name: "Elm Fictional Motors", rooftops: rooftops.map((r) => ({ ...r, timeZone: "Eastern Standard Time" })) })).handlers);
    server.use(...fakeOnboarding(otherTenantId, { rooftops, profiles: [null] }).handlers);
    fake.answerWith("sms/business-profile", () => problemResponse(409, "provisioning-failed", "The action could not run.", { reasonCode: "provisioning-busy" }));
    await user.click(within(panel()).getByRole("button", { name: "Run register business" }));
    const words = "Another setup step for this dealer was running, so this one did not start.";
    expect(await within(panel()).findByText(words)).toBeInTheDocument();
    // Another dealer, then back: the first dealer's outcome was kept for that dealer's page only.
    await user.click(screen.getByRole("link", { name: "Test other dealer" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Elm Fictional Motors" })).toBeInTheDocument();
    await screen.findByRole("region", { name: "Step 3: Register business" });
    expect(within(panel()).queryByText(words)).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Test back" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Birch Fictional Motors" })).toBeInTheDocument();
    await screen.findByRole("region", { name: "Step 3: Register business" });
    expect(within(panel()).queryByText(words)).not.toBeInTheDocument();
  });

  it("A_re_read_that_does_not_land_in_30_seconds_releases_the_step_and_says_so", async () => {
    const { fake } = await open({ profiles: [null] }, { path: paths.dealerTexting(tenantId, { step: "subaccount" }) });
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"], shouldAdvanceTime: true });
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    let land: (response: Response) => void = () => undefined;
    fake.answerWith(
      "",
      () =>
        new Promise<Response>((resolve) => {
          land = resolve;
        }),
    );
    await user.click(within(panel()).getByRole("button", { name: "Run twilio account" }));
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "sms/subaccount")).toHaveLength(1);
    });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(rereadTimeoutMs);
    });
    expect(await within(panel()).findByText(/The status could not be read again yet\./)).toBeInTheDocument();
    // The step is released (no longer busy), and a later read that lands takes the line away.
    expect(within(panel()).getByRole("button", { name: /^Next:/ })).not.toHaveAttribute("aria-disabled", "true");
    fake.answerWith("", undefined);
    land(HttpResponse.json(fake.overview()));
    await waitFor(() => {
      expect(within(panel()).queryByText(/The status could not be read again yet\./)).not.toBeInTheDocument();
    });
  });

  it("A_step_whose_re_read_timed_out_can_be_run_again", async () => {
    const { fake } = await open(
      { profiles: [null], connections: [connection("Sms", { config: { subaccountSid: "test-subaccount-1" } })] },
      { path: paths.dealerTexting(tenantId, { step: "business-profile" }) },
    );
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"], shouldAdvanceTime: true });
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    // The action's own check reads first; the read after it never lands.
    let refuse: () => void = () => undefined;
    fake.answerWith(
      "sms/business-profile",
      () =>
        new Promise<Response>((resolve) => {
          refuse = () => {
            resolve(problemResponse(503, "provider-unavailable", "The provider is unavailable."));
          };
        }),
    );
    await user.click(within(panel()).getByRole("button", { name: "Run register business" }));
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "sms/business-profile")).toHaveLength(1);
    });
    fake.answerWith("", () => new Promise<Response>(() => undefined));
    refuse();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(rereadTimeoutMs);
    });
    expect(await within(panel()).findByText(/The status could not be read again yet\./)).toBeInTheDocument();
    const again = within(panel()).getByRole("button", { name: "Run register business" });
    expect(again).not.toHaveAttribute("aria-disabled", "true");
    fake.answerWith("", undefined);
    fake.answerWith("sms/business-profile", undefined);
    await user.click(again);
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "sms/business-profile")).toHaveLength(2);
    });
  });

  it("An_old_outcome_is_not_shown_once_the_step_moved_on", async () => {
    const { fake, user } = await open(doneUpTo("business-profile"), { path: paths.dealerTexting(tenantId, { step: "brand" }) });
    fake.answerWith("sms/brand", () => problemResponse(409, "provisioning-failed", "The action could not run.", { reasonCode: "out-of-order" }));
    await user.click(within(panel()).getByRole("button", { name: "Run register brand" }));
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Register the brand" }));
    expect(await within(panel()).findByText("An earlier step is not done yet.")).toBeInTheDocument();
    // Someone else registers the brand: the refusal no longer sits under the new status.
    fake.setStep({ track: "SmsBrand", step: "brand", status: "WaitingOnProvider" });
    act(() => {
      focusManager.setFocused(false);
    });
    act(() => {
      focusManager.setFocused(true);
    });
    await waitFor(() => {
      expect(railButton(/^4\. Register brand, Waiting$/)).toBeInTheDocument();
    });
    expect(within(panel()).queryByText("An earlier step is not done yet.")).not.toBeInTheDocument();
  });

  it("Closed_dealer_is_read_only", async () => {
    await open(doneUpTo("messaging-service"), { path: paths.dealerTexting(tenantId, { step: "carrier-optout" }), status: "Closed" });
    expect(within(panel()).queryByRole("button", { name: "Mark as done" })).not.toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: /^Run/ })).not.toBeInTheDocument();
    expect(within(panel()).getByRole("textbox", { name: "Notes for this step" })).toBeDisabled();
    expect(within(panel()).getByText("Not started", { exact: false })).toBeInTheDocument();
  });
});
