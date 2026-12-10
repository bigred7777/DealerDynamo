import { focusManager } from "@tanstack/react-query";
import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { HttpResponse } from "msw";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { paths, routePatterns } from "../../app/paths";
import { routes } from "../../app/routes";
import { BackButton } from "../../test/BackButton";
import { fakeAccountServer } from "../../test/fakeAccount";
import { connection } from "../../test/fixtures/limits";
import { fakeOnboarding, type FakeOnboardingOptions, type StepRowFixture } from "../../test/fixtures/onboarding";
import { fakeDealer, fakeRooftopId, fakeServerNow, fakeTenantId, tenantDetail } from "../../test/fixtures/tenants";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { DealerLayout } from "../dealers/DealerLayout";
import { useDealer, useDealerTenantId } from "../dealers/useDealer";
import { ActionOutcome } from "./ActionOutcome";
import { ConfirmActionDialog } from "./ConfirmActionDialog";
import { wizardSteps, type WizardStepState } from "./onboardingModel";
import { fastPollMs, firstIncomplete, slowPollMs } from "./onboardingStatus";
import { StepPanel } from "./StepPanel";
import { connectionsKey, useOnboarding } from "./useOnboarding";
import { useProvisioningAction } from "./useProvisioningAction";
import { useWizardStep } from "./useWizardStep";
import { WizardLayout } from "./WizardLayout";

const tenantId = fakeTenantId(41);
const north = fakeRooftopId(1);
const rooftops = [
  { id: north, name: "Example North Store" },
  { id: fakeRooftopId(2), name: "Example South Store" },
];
const at = (minutesAgo: number) => new Date(fakeServerNow.getTime() - minutesAgo * 60_000).toISOString();

type ActionPath = "sms/subaccount" | "sms/business-profile" | "sms/brand" | "sms/messaging-service";
const actions: Partial<Record<string, ActionPath>> = {
  subaccount: "sms/subaccount",
  "business-profile": "sms/business-profile",
  brand: "sms/brand",
  "messaging-service": "sms/messaging-service",
};

/**
 * A minimal wizard page built only from the framework (the real texting page comes later): the group's brand steps, then the first
 * store's steps. Provisioned steps run their action (the brand step after a confirmation); manual steps offer "Mark as done".
 */
function TestWizardPage({ now }: { now: () => Date }) {
  const id = useDealerTenantId();
  const { tenant, isClosed } = useDealer(id);
  const steps = (tracks: Parameters<typeof wizardSteps>[0], connections: Parameters<typeof wizardSteps>[1], when: Date): WizardStepState[] => [
    ...wizardSteps(tracks, connections, "SmsBrand", null, when),
    ...wizardSteps(tracks, connections, "SmsRooftop", north, when),
  ];
  const onboarding = useOnboarding(id, { now, watch: (tracks, when) => steps(tracks, [], when).map((s) => s.status) });
  const all = onboarding.tracks === undefined ? [] : steps(onboarding.tracks, onboarding.connections.data ?? [], now());
  const { current, select } = useWizardStep(
    all.map((s) => s.definition.id),
    onboarding.tracks === undefined ? undefined : (firstIncomplete(all)?.definition.id ?? all[0]?.definition.id),
  );
  const [confirming, setConfirming] = useState(false);
  const action = useProvisioningAction({
    tenantId: id,
    send: (api, path: ActionPath) => {
      const request = { params: { path: { tenantId: id } }, body: { rooftopId: null } };
      switch (path) {
        case "sms/subaccount":
          return api.POST("/ops/tenants/{tenantId}/onboarding/sms/subaccount", request);
        case "sms/business-profile":
          // The body's address and contact are required members: null sends no profile (the stored one is used).
          return api.POST("/ops/tenants/{tenantId}/onboarding/sms/business-profile", { ...request, body: { rooftopId: null, address: null, contact: null } });
        case "sms/brand":
          return api.POST("/ops/tenants/{tenantId}/onboarding/sms/brand", request);
        case "sms/messaging-service":
          return api.POST("/ops/tenants/{tenantId}/onboarding/sms/messaging-service", request);
      }
    },
    alsoRefresh: [connectionsKey(id)],
  });
  if (tenant === undefined || onboarding.tracks === undefined) return <p>Loading</p>;
  const selected = all.find((s) => s.definition.id === current) ?? all[0];
  if (selected === undefined) return null;
  const path = actions[selected.definition.id];
  const run =
    path === undefined
      ? undefined
      : () => {
          if (selected.definition.id === "brand") setConfirming(true);
          else void action.run(path);
        };
  return (
    <>
      {onboarding.refreshProblem !== undefined && <p role="status">The setup could not be refreshed.</p>}
      <WizardLayout
        label="Texting setup steps"
        current={selected.definition.id}
        onSelect={(next) => {
          action.clear();
          select(next);
        }}
        groups={[
          { label: "Brand: Whole group", steps: all.slice(0, 7).map((s) => ({ id: s.definition.id, title: s.definition.title, status: s.status })) },
          { label: "Store: Example North Store", steps: all.slice(7).map((s) => ({ id: s.definition.id, title: s.definition.title, status: s.status })) },
        ]}
      >
        <StepPanel
          key={selected.definition.id}
          step={selected}
          lastRefreshed={onboarding.lastRefreshed}
          onRefresh={onboarding.refetch}
          readOnly={isClosed}
          onRun={selected.status.state === "done" || selected.status.state === "waiting" ? undefined : run}
          runLabel={`Run ${selected.definition.title.toLowerCase()}`}
          runBusy={action.busy}
          manual={selected.definition.manual ? { tenantId: id, rooftopId: selected.definition.track === "SmsRooftop" ? north : null, confirmation: <p>It means the check is done.</p> } : undefined}
          outcome={<ActionOutcome outcome={action.outcome} track={selected.definition.track} onReload={() => void onboarding.refetch()} />}
        >
          <label>
            Notes for this step <input name="notes" />
          </label>
        </StepPanel>
      </WizardLayout>
      {confirming && path !== undefined && (
        <ConfirmActionDialog
          title="Register the brand with the carriers?"
          confirmLabel="Register the brand"
          tone="danger"
          busy={action.busy}
          onClose={() => {
            setConfirming(false);
          }}
          onConfirm={() => {
            void action.run(path).then(() => {
              setConfirming(false);
            });
          }}
        >
          <p>This registers the brand with the carriers' registry. It cannot be withdrawn here.</p>
        </ConfirmActionDialog>
      )}
    </>
  );
}

/** Steps done up to and including `upTo` of the group's brand (the profile saved, the Twilio account made). */
function doneUpTo(upTo: string): Pick<FakeOnboardingOptions, "rows" | "profiles" | "connections"> {
  const order = ["business-profile", "brand", "campaign", "messaging-service", "carrier-optout"];
  const rows: StepRowFixture[] = order.slice(0, order.indexOf(upTo) + 1).map((step) => ({ track: "SmsBrand", step, status: "Done", updatedAt: at(600) }));
  return { rows, profiles: [null], connections: [connection("Sms", { config: { subaccountSid: "test-subaccount-1" } })] };
}

interface OpenOptions {
  path?: string;
  status?: "Active" | "Closed";
  now?: () => Date;
}

async function open(options: Partial<FakeOnboardingOptions> = {}, { path = paths.dealerTexting(tenantId), status = "Active", now = () => fakeServerNow }: OpenOptions = {}) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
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
  await screen.findByRole("navigation", { name: "Texting setup steps" });
  return { app, fake, user: userEvent.setup() };
}

const rail = () => screen.getByRole("navigation", { name: "Texting setup steps" });
const railButton = (name: RegExp) => within(rail()).getByRole("button", { name });
const panel = () => screen.getByRole("region", { name: /^Step \d+:/ });
const next = () => within(panel()).getByRole("button", { name: /^Next:/ });

afterEach(() => {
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
    // Choosing a step is a history entry, and its heading takes focus.
    await user.click(railButton(/^2\. Twilio account/));
    const heading = await screen.findByRole("heading", { level: 3, name: "Step 2: Twilio account" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(app.location()).toBe(paths.dealerTexting(tenantId, { step: "subaccount" }));
    await user.click(screen.getByRole("button", { name: "Test back" }));
    expect(await screen.findByRole("heading", { level: 3, name: "Step 4: Register brand" })).toBeInTheDocument();
    // A step in the address wins; an unknown one falls back.
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Unknown_step_in_the_address_falls_back_to_the_first_incomplete", async () => {
    const { app } = await open(doneUpTo("brand"), { path: paths.dealerTexting(tenantId, { step: "no-such-step" }) });
    expect(await screen.findByRole("heading", { level: 3, name: "Step 5: Campaign" })).toBeInTheDocument();
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerTexting(tenantId, { step: "campaign" }));
    });
  });

  it("Next_is_disabled_until_the_server_says_done", async () => {
    const { user } = await open({ ...doneUpTo("business-profile"), actionDelay: 0 }, { path: paths.dealerTexting(tenantId, { step: "messaging-service" }) });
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
    const options = doneUpTo("business-profile");
    const { user } = await open(
      { ...options, rows: [...(options.rows ?? []), { track: "SmsBrand", step: "brand", status: "ActionRequired", lastError: "brand-failed:30794" }] },
      { path: paths.dealerTexting(tenantId, { step: "brand" }) },
    );
    const box = panel();
    expect(within(box).getByText("Needs attention", { exact: false })).toBeInTheDocument();
    expect(within(box).getByText("The carriers' registry rejected the brand.")).toBeInTheDocument();
    expect(within(box).getByText(/Check the business details and company type/)).toBeInTheDocument();
    expect(within(box).getByText("Code for support: brand-failed:30794")).toBeInTheDocument();
    expect(within(box).getByText("Provider's code: 30794")).toBeInTheDocument();
    expect(next()).toBeDisabled();
    // The inputs stay, and so does what was typed, when the status changes under it.
    await user.type(within(box).getByRole("textbox", { name: "Notes for this step" }), "typed before");
    expect(await axe(document.body)).toHaveNoViolations();

    // A step marked failed by staff says so, also without a code.
    await user.click(railButton(/^1\. Business details/));
    await screen.findByRole("heading", { level: 3, name: "Step 1: Business details" });
  });

  it("Failed_status_from_staff_shows_failed_words", async () => {
    const options = doneUpTo("messaging-service");
    await open(
      { ...options, rows: [...(options.rows ?? []), { track: "SmsBrand", step: "carrier-optout", status: "Failed" }] },
      { path: paths.dealerTexting(tenantId, { step: "carrier-optout" }) },
    );
    expect(within(panel()).getByText("Staff marked this step as failed.")).toBeInTheDocument();
    expect(railButton(/^7\. Carrier opt-out, Failed$/)).toBeInTheDocument();
  });

  it("Provisioned_steps_have_no_mark_done_control", async () => {
    const { user } = await open(doneUpTo("business-profile"));
    for (const name of [/^2\. Twilio account/, /^3\. Register business/, /^4\. Register brand/, /^5\. Campaign/, /^6\. Messaging service/, /^8\. Phone number/, /^9\. Test text/]) {
      await user.click(railButton(name));
      await waitFor(() => {
        expect(railButton(name)).toHaveAttribute("aria-current", "step");
      });
      expect(within(panel()).queryByRole("button", { name: /Mark as done/ })).not.toBeInTheDocument();
      expect(within(panel()).getByText(/^(Done when|Marked as done)/)).toBeInTheDocument();
    }
    // Manual steps do have it.
    await user.click(railButton(/^7\. Carrier opt-out/));
    expect(await within(panel()).findByRole("button", { name: "Mark as done" })).toBeInTheDocument();
  });

  it("Waiting_step_polls_and_offers_check_now", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const options = doneUpTo("business-profile");
    const { fake, user } = await open(
      { ...options, rows: [...(options.rows ?? []), { track: "SmsBrand", step: "brand", status: "WaitingOnProvider", updatedAt: "2026-12-08T17:30:00Z" }] },
      { path: paths.dealerTexting(tenantId, { step: "brand" }) },
    );
    const box = panel();
    expect(within(box).getByText(/The carriers' registry is reviewing the brand/)).toBeInTheDocument();
    expect(within(box).getByText("Submitted 8 Dec 2026, 12:30 PM EST")).toBeInTheDocument();
    expect(within(box).getByText("We ask Twilio for the result every 15 minutes.")).toBeInTheDocument();
    expect(within(box).getByText(/^This page last refreshed at \d+ Dec 2026, \d+:\d\d (AM|PM) EST\.$/)).toBeInTheDocument();
    // No action on a waiting step: running it again would only delay the next check.
    expect(within(box).queryByRole("button", { name: /^Run/ })).not.toBeInTheDocument();

    // A waiting step is re-read every 60 seconds, not every 15.
    const reads = fake.reads();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(fastPollMs);
    });
    expect(fake.reads()).toBe(reads);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(slowPollMs - fastPollMs);
    });
    await waitFor(() => {
      expect(fake.reads()).toBe(reads + 1);
    });

    // "Refresh now" only re-reads: no action is sent.
    await user.click(within(box).getByRole("button", { name: "Refresh now" }));
    await waitFor(() => {
      expect(fake.reads()).toBe(reads + 2);
    });
    expect(fake.requests.filter((r) => r.method !== "GET")).toEqual([]);

    // The reconciler approves the brand: the next poll shows it, says it once, and moves nothing.
    await user.type(within(box).getByRole("textbox", { name: "Notes for this step" }), "kept");
    const focused = document.activeElement;
    fake.setStep({ track: "SmsBrand", step: "brand", status: "Done", updatedBy: "onboarding-reconciler" });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(slowPollMs);
    });
    await waitFor(() => {
      expect(screen.getByTestId("wizard-announcer")).toHaveTextContent("Register brand: Done.");
    });
    expect(panel()).toBe(box);
    expect(within(box).getByRole("textbox", { name: "Notes for this step" })).toHaveValue("kept");
    expect(document.activeElement).toBe(focused);
    expect(next()).toBeEnabled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Polling_stops_when_nothing_is_in_progress_and_when_hidden", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const options = doneUpTo("business-profile");
    const { fake } = await open({ ...options, rows: [...(options.rows ?? []), { track: "SmsBrand", step: "brand", status: "InProgress", updatedAt: at(1) }] }, {
      path: paths.dealerTexting(tenantId, { step: "brand" }),
    });
    expect(within(panel()).getByText("This step is running now. This page refreshes by itself.")).toBeInTheDocument();
    // Running: every 15 seconds.
    let reads = fake.reads();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(fastPollMs);
    });
    await waitFor(() => {
      expect(fake.reads()).toBe(reads + 1);
    });

    // Hidden: no polls; back: one catch-up read.
    act(() => {
      focusManager.setFocused(false);
    });
    reads = fake.reads();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(fastPollMs * 4);
    });
    expect(fake.reads()).toBe(reads);
    act(() => {
      focusManager.setFocused(true);
    });
    await waitFor(() => {
      expect(fake.reads()).toBe(reads + 1);
    });

    // It finishes: nothing on screen runs or waits, so polling stops.
    fake.setStep({ track: "SmsBrand", step: "brand", status: "Done" });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(fastPollMs);
    });
    await waitFor(() => {
      expect(railButton(/^4\. Register brand, Done$/)).toBeInTheDocument();
    });
    reads = fake.reads();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(slowPollMs * 3);
    });
    expect(fake.reads()).toBe(reads);
  });

  it("Unfinished_step_says_run_it_again_and_is_not_polled", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const options = doneUpTo("business-profile");
    const { fake } = await open(
      { ...options, rows: [...(options.rows ?? []), { track: "SmsBrand", step: "brand", status: "InProgress", lastError: "provider-outcome-unknown", updatedAt: at(1) }] },
      { path: paths.dealerTexting(tenantId, { step: "brand" }) },
    );
    const box = panel();
    expect(within(box).getByText("This did not finish. Run it again.")).toBeInTheDocument();
    expect(within(box).getByText(/^Reason: /)).toBeInTheDocument();
    expect(within(box).getByText("Code for support: provider-outcome-unknown")).toBeInTheDocument();
    expect(within(box).getByRole("button", { name: "Run register brand" })).toBeInTheDocument();
    const reads = fake.reads();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(slowPollMs * 2);
    });
    expect(fake.reads()).toBe(reads);
  });

  it("A_poll_that_fails_keeps_the_data_and_says_so_once", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const options = doneUpTo("business-profile");
    const { fake } = await open(
      { ...options, rows: [...(options.rows ?? []), { track: "SmsBrand", step: "brand", status: "WaitingOnProvider", updatedAt: at(30) }] },
      { path: paths.dealerTexting(tenantId, { step: "brand" }) },
    );
    fake.answerWith("", () => problemResponse(403, "forbidden", "Not allowed."));
    await act(async () => {
      await vi.advanceTimersByTimeAsync(slowPollMs);
    });
    expect(await screen.findByText("The setup could not be refreshed.")).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 3, name: "Step 4: Register brand" })).toBeInTheDocument();
  });

  it("Manual_step_can_be_marked_done_with_confirmation", async () => {
    const options = doneUpTo("messaging-service");
    const { fake, user } = await open(
      { ...options, rows: [...(options.rows ?? []), { track: "SmsBrand", step: "carrier-optout", status: "ActionRequired" }] },
      { path: paths.dealerTexting(tenantId, { step: "carrier-optout" }) },
    );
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
    // The button is gone once the re-read shows Done: the heading takes focus.
    const heading = screen.getByRole("heading", { level: 3, name: "Step 7: Carrier opt-out" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(within(panel()).queryByRole("button", { name: "Mark as done" })).not.toBeInTheDocument();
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

  it("Actions_are_sent_once_and_their_outcomes_explained", async () => {
    const { fake, user } = await open({ profiles: [null] }, { path: paths.dealerTexting(tenantId, { step: "subaccount" }) });
    // Twilio account: one request however often it is pressed; the connection is read again.
    const runButton = within(panel()).getByRole("button", { name: "Run twilio account" });
    await user.dblClick(runButton);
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
    await waitFor(() => {
      expect(fake.reads()).toBeGreaterThan(reads);
    });

    // No answer: not confirmed, never retried.
    fake.answerWith("sms/business-profile", () => HttpResponse.error());
    await user.click(within(panel()).getByRole("button", { name: "Run register business" }));
    expect(await within(panel()).findByText("We could not confirm whether this worked.")).toBeInTheDocument();
    // A 502 with a reason code is a known answer.
    fake.answerWith("sms/business-profile", () =>
      problemResponse(502, "provisioning-failed", "The provider call did not complete.", { reasonCode: "provider-outcome-unknown" }),
    );
    await user.click(within(panel()).getByRole("button", { name: "Run register business" }));
    expect(await within(panel()).findByText("Code for support: provider-outcome-unknown")).toBeInTheDocument();
    expect(fake.requests.filter((r) => r.path === "sms/business-profile")).toHaveLength(3);
    expect(await axe(document.body)).toHaveNoViolations();

    // The server's own refusal: the step to finish first.
    fake.answerWith("sms/business-profile", undefined);
    await user.click(railButton(/^4\. Register brand/));
    await user.click(await within(panel()).findByRole("button", { name: "Run register brand" }));
    const confirm = await screen.findByRole("dialog", { name: "Register the brand with the carriers?" });
    await user.click(within(confirm).getByRole("button", { name: "Register the brand" }));
    expect(await within(panel()).findByText('Finish "Register business" first.')).toBeInTheDocument();
  });

  it("Closed_dealer_is_read_only", async () => {
    const options = doneUpTo("messaging-service");
    await open(options, { path: paths.dealerTexting(tenantId, { step: "carrier-optout" }), status: "Closed" });
    expect(within(panel()).queryByRole("button", { name: "Mark as done" })).not.toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: /^Run/ })).not.toBeInTheDocument();
    expect(within(panel()).getByText("Not started", { exact: false })).toBeInTheDocument();
  });
});
