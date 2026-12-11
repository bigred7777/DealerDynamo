import { QueryClientProvider, useMutationState, type QueryClient } from "@tanstack/react-query";
import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { createContext, useContext, useState, type ReactNode } from "react";
import { MemoryRouter } from "react-router";
import { describe, expect, it, vi } from "vitest";
import { toApiError } from "../../../api/problem";
import { createQueryClient, currentSessionGeneration, startMutationIn } from "../../../api/queryClient";
import { ViewAsTestArea, DealerTestArea } from "../../../test/adminArea";
import { fakeAdminServer, fakeSessionId, liveSession, recordSessionLosses } from "../../../test/fixtures/admin";
import { fakeRooftopId } from "../../../test/fixtures/tenants";
import { server } from "../../../test/server";
import { appSettled } from "../../../test/settled";
import { dealerArea, useAdminArea, viewAsArea, type AdminAreaContextValue } from "./AdminAreaContext";
import { AdminAreaProvider } from "./AdminAreaProvider";
import { AdminAreaLeftError, adminKey } from "./adminKeys";
import { useAdminMutation } from "./useAdminMutation";
import { useAdminQuery, type AdminReadParams } from "./useAdminQuery";

// Fix round 1 of the Task 2 review: a page kept mounted while only the dealer, session or mode changes (React Router keeps it when
// only `:tenantId` changes), and query options that must not reach `useQuery`.

const dealerA = "00000000-0000-4000-8000-00000000d001";
const dealerB = "00000000-0000-4000-8000-00000000d002";
const store = fakeRooftopId(1);
const ignore = () => undefined;

function setup(): { queryClient: QueryClient; wrap: (ui: ReactNode) => ReactNode } {
  const queryClient = createQueryClient({ retryDelay: 0 });
  const wrap = (ui: ReactNode) => (
    <QueryClientProvider client={queryClient}>
      <MemoryRouter>{ui}</MemoryRouter>
    </QueryClientProvider>
  );
  return { queryClient, wrap };
}

function withFake(options: Parameters<typeof fakeAdminServer>[0]) {
  const fake = fakeAdminServer(options);
  server.use(...fake.handlers);
  return fake;
}

/** Saves a setting; both its hook-level and its per-call callbacks write into the cache of the area shown when they run. */
function SaveSetting({ queryClient, calls }: { queryClient: QueryClient; calls: string[] }) {
  const area = useAdminArea();
  const write = (what: string) => {
    calls.push(what);
    queryClient.setQueryData(adminKey(area, "written"), what);
  };
  const mutation = useAdminMutation({
    mutationFn: async (value: string, { api }) => {
      const { error, response } = await api.PUT("/api/settings/{key}", { params: { path: { key: "sms.enabled" } }, body: { rooftopId: store, value } });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: () => {
      write("hook onSuccess");
    },
    onError: () => {
      write("hook onError");
    },
    onSettled: () => {
      write("hook onSettled");
    },
  });
  return (
    <button
      type="button"
      onClick={() => {
        mutation.mutate("false", {
          onSuccess: () => {
            write("call onSuccess");
          },
          onSettled: () => {
            write("call onSettled");
          },
        });
      }}
    >
      Save
    </button>
  );
}

const writtenQueries = (queryClient: QueryClient) =>
  queryClient.getQueryCache().findAll({ predicate: (q) => q.queryKey.at(-1) === "written" });

/** Starts a held write in area `from`, re-renders the same tree as area `to`, then lets the write answer. */
async function writeAcross(from: AdminAreaContextValue, to: AdminAreaContextValue, fake: ReturnType<typeof fakeAdminServer>) {
  const { wrap, queryClient } = setup();
  const calls: string[] = [];
  const held = fake.hold("PUT", "/api/settings/sms.enabled");
  const tree = (value: AdminAreaContextValue) => wrap(<AdminAreaProvider value={value}><SaveSetting queryClient={queryClient} calls={calls} /></AdminAreaProvider>);
  const view = render(tree(from));
  await userEvent.click(screen.getByRole("button", { name: "Save" }));
  await held.arrived;
  view.rerender(tree(to));
  held.release();
  await appSettled();
  return { calls, queryClient };
}

describe("a write that answers after the area changed in the same mount", () => {
  it("Late_write_callbacks_do_not_run_after_switching_dealer", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "operator", sessions: [liveSession(1)] });
    withFake({ tenantId: dealerB, caller: "operator", sessions: [liveSession(2)] });
    const a = viewAsArea({ tenantId: dealerA, sessionId: fakeSessionId(1), viewerName: null, onSessionLost: ignore });
    const b = viewAsArea({ tenantId: dealerB, sessionId: fakeSessionId(2), viewerName: null, onSessionLost: ignore });
    const { calls, queryClient } = await writeAcross(a, b, fake);
    expect(fake.settingRows()).toHaveLength(1);
    expect(calls).toEqual([]);
    expect(writtenQueries(queryClient)).toEqual([]);
  });

  it("Late_write_callbacks_do_not_run_after_a_new_session_of_the_same_dealer", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "operator", sessions: [liveSession(1), liveSession(3)] });
    const first = viewAsArea({ tenantId: dealerA, sessionId: fakeSessionId(1), viewerName: null, onSessionLost: ignore });
    const second = viewAsArea({ tenantId: dealerA, sessionId: fakeSessionId(3), viewerName: null, onSessionLost: ignore });
    const { calls, queryClient } = await writeAcross(first, second, fake);
    expect(calls).toEqual([]);
    expect(writtenQueries(queryClient)).toEqual([]);
  });

  it("Late_write_callbacks_do_not_run_after_switching_from_dealer_mode_to_view_as", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "dealerAdmin" });
    const own = dealerArea({ tenantId: dealerA, viewerName: null });
    const viewing = viewAsArea({ tenantId: dealerA, sessionId: fakeSessionId(1), viewerName: null, onSessionLost: ignore });
    const { calls, queryClient } = await writeAcross(own, viewing, fake);
    expect(calls).toEqual([]);
    expect(writtenQueries(queryClient)).toEqual([]);
  });

  it("Write_callbacks_run_when_the_area_did_not_change", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "dealerAdmin" });
    const own = dealerArea({ tenantId: dealerA, viewerName: null });
    const { calls } = await writeAcross(own, own, fake);
    expect([...calls].sort()).toEqual(["call onSettled", "call onSuccess", "hook onSettled", "hook onSuccess"]);
  });
});

/** One click: save, then switch the shared area (the page stays mounted). */
function SaveThenSwitch({ to, queryClient, calls }: { to: AdminAreaContextValue; queryClient: QueryClient; calls: string[] }) {
  const area = useAdminArea();
  const [, setShown] = useShownArea();
  const write = (what: string) => {
    calls.push(`${what} (${area.tenantId} ${area.mode})`);
    queryClient.setQueryData(adminKey(area, "written"), what);
  };
  const mutation = useAdminMutation({
    mutationFn: async (value: string, { api }) => {
      const { error, response } = await api.PUT("/api/settings/{key}", { params: { path: { key: "sms.enabled" } }, body: { rooftopId: store, value } });
      if (!response.ok) throw toApiError(response, error);
    },
    onMutate: () => {
      write("hook onMutate");
    },
    onSuccess: () => {
      write("hook onSuccess");
    },
    onError: () => {
      write("hook onError");
    },
    onSettled: () => {
      write("hook onSettled");
    },
  });
  return (
    <button
      type="button"
      onClick={() => {
        mutation.mutate("false", {
          onSettled: () => {
            write("call onSettled");
          },
        });
        setShown(to);
      }}
    >
      Save and switch
    </button>
  );
}

const ShownArea = createContext<[AdminAreaContextValue, (value: AdminAreaContextValue) => void] | undefined>(undefined);
function useShownArea() {
  const shown = useContext(ShownArea);
  if (shown === undefined) throw new Error("No ShownArea.");
  return shown;
}
function SwitchableArea({ from, children }: { from: AdminAreaContextValue; children: ReactNode }) {
  const state = useState(from);
  return (
    <ShownArea value={state}>
      <AdminAreaProvider value={state[0]}>{children}</AdminAreaProvider>
    </ShownArea>
  );
}

/** Clicks once (save, then switch to `to`) and returns every request that reached the network, with its headers, and the callbacks. */
async function saveThenSwitch(from: AdminAreaContextValue, to: AdminAreaContextValue) {
  const sent: string[] = [];
  const listener = ({ request }: { request: Request }) => {
    if (request.method === "PUT") {
      sent.push(`${new URL(request.url).pathname} ${request.headers.get("X-Impersonate-Tenant") ?? "-"} ${request.headers.get("X-Impersonation-Session") ?? "-"}`);
    }
  };
  server.events.on("request:start", listener);
  const { wrap, queryClient } = setup();
  const calls: string[] = [];
  render(wrap(<SwitchableArea from={from}><SaveThenSwitch to={to} queryClient={queryClient} calls={calls} /></SwitchableArea>));
  await userEvent.click(screen.getByRole("button", { name: "Save and switch" }));
  await appSettled();
  server.events.removeListener("request:start", listener);
  return { sent, calls, queryClient };
}

describe("a write started in the same click that switches the area", () => {
  // Chosen behaviour: the write belongs to the area it was started in. If that area is no longer the one shown when the write would
  // be sent, nothing is sent (here: the switch lands within the microtasks before TanStack runs the mutation function). It never goes
  // to the new area and never with the new area's headers, and no callback runs for either area.
  it("Same_click_switch_from_dealer_A_to_dealer_B_sends_nothing", async () => {
    const fakeA = withFake({ tenantId: dealerA, caller: "operator", sessions: [liveSession(1)] });
    const fakeB = withFake({ tenantId: dealerB, caller: "operator", sessions: [liveSession(2)] });
    const a = viewAsArea({ tenantId: dealerA, sessionId: fakeSessionId(1), viewerName: null, onSessionLost: ignore });
    const b = viewAsArea({ tenantId: dealerB, sessionId: fakeSessionId(2), viewerName: null, onSessionLost: ignore });
    const { sent, calls, queryClient } = await saveThenSwitch(a, b);
    expect(sent).toEqual([]);
    expect(fakeA.requests).toEqual([]);
    expect(fakeB.requests).toEqual([]);
    expect(calls).toEqual([]);
    expect(writtenQueries(queryClient)).toEqual([]);
  });

  it("Same_click_switch_to_a_new_session_of_the_same_dealer_sends_nothing", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "operator", sessions: [liveSession(1), liveSession(3)] });
    const first = viewAsArea({ tenantId: dealerA, sessionId: fakeSessionId(1), viewerName: null, onSessionLost: ignore });
    const second = viewAsArea({ tenantId: dealerA, sessionId: fakeSessionId(3), viewerName: null, onSessionLost: ignore });
    const { sent, calls, queryClient } = await saveThenSwitch(first, second);
    expect(sent).toEqual([]);
    expect(fake.requests).toEqual([]);
    expect(calls).toEqual([]);
    expect(writtenQueries(queryClient)).toEqual([]);
  });

  it("Same_click_switch_from_dealer_mode_to_view_as_sends_nothing_and_never_with_headers", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "dealerAdmin" });
    const own = dealerArea({ tenantId: dealerA, viewerName: null });
    const viewing = viewAsArea({ tenantId: dealerA, sessionId: fakeSessionId(1), viewerName: null, onSessionLost: ignore });
    const { sent, calls, queryClient } = await saveThenSwitch(own, viewing);
    expect(sent).toEqual([]);
    expect(fake.requests).toEqual([]);
    expect(calls).toEqual([]);
    expect(writtenQueries(queryClient)).toEqual([]);
  });

  it("Same_click_without_a_switch_sends_the_write_with_its_own_headers", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "operator", sessions: [liveSession(1)] });
    const a = viewAsArea({ tenantId: dealerA, sessionId: fakeSessionId(1), viewerName: null, onSessionLost: ignore });
    const { sent, calls } = await saveThenSwitch(a, a);
    expect(sent).toEqual([`/api/settings/sms.enabled ${dealerA} ${fakeSessionId(1)}`]);
    expect(fake.settingRows()).toHaveLength(1);
    expect(calls.map((c) => c.split(" (")[0]).sort()).toEqual(["call onSettled", "hook onMutate", "hook onSettled", "hook onSuccess"]);
  });
});

describe("a run without the note of its start", () => {
  it("A_run_not_started_through_the_hooks_mutate_is_refused_and_sends_nothing", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "dealerAdmin" });
    const held = fake.hold("PUT", "/api/settings/sms.enabled");
    const { wrap, queryClient } = setup();
    const calls: string[] = [];
    render(wrap(<DealerTestArea tenantId={dealerA}><SaveSetting queryClient={queryClient} calls={calls} /></DealerTestArea>));
    await userEvent.click(screen.getByRole("button", { name: "Save" }));
    await held.arrived;
    const [mutation] = queryClient.getMutationCache().getAll();
    if (mutation === undefined) throw new Error("No mutation.");
    // A new run with the hook's own options, started around the hook: the app's session is bound, but no area note is.
    const copy = queryClient.getMutationCache().build(queryClient, mutation.options);
    const again = startMutationIn(currentSessionGeneration(), () => copy.execute("true"));
    await expect(again).rejects.toBeInstanceOf(AdminAreaLeftError);
    held.release();
    await appSettled();
    expect(fake.requests.map((r) => r.method)).toEqual(["PUT"]);
    expect(calls).not.toContain("hook onError");
  });
});

/** Reads the overview with `options` given as a variable (not a literal, so TypeScript's excess-property check does not apply). */
function Overview({ options }: { options: object }) {
  const overview = useAdminQuery("/api/admin/overview", {}, options);
  return <p>{overview.data === undefined ? "Loading" : `Dealer: ${overview.data.name}`}</p>;
}

function Settings({ options }: { options: object }) {
  const settings = useAdminQuery("/api/settings", {}, options);
  return <p>{settings.data === undefined ? "Loading settings" : `Settings: ${String(settings.data.length)}`}</p>;
}

const placeholder = { name: "Placeholder Motors", status: "Active", trialEndsAt: null, channels: [], rooftops: [] };

describe("useAdminQuery owns its options", () => {
  it("Forbidden_options_in_a_non_literal_object_have_no_effect: placeholderData", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "operator", name: "Example Motors Group", sessions: [liveSession(1)] });
    const held = fake.hold("GET", "/api/admin/overview");
    const { wrap } = setup();
    render(wrap(<ViewAsTestArea tenantId={dealerA} sessionId={fakeSessionId(1)}><Overview options={{ placeholderData: placeholder }} /></ViewAsTestArea>));
    await held.arrived;
    expect(screen.getByText("Loading")).toBeInTheDocument();
    held.release();
    expect(await screen.findByText("Dealer: Example Motors Group")).toBeInTheDocument();
  });

  it("Forbidden_options_in_a_non_literal_object_have_no_effect: queryKeyHashFn", async () => {
    withFake({ tenantId: dealerA, caller: "dealerAdmin", name: "Example Motors Group" });
    const { wrap, queryClient } = setup();
    const options = { queryKeyHashFn: () => "one hash for everything" };
    render(wrap(<DealerTestArea tenantId={dealerA}><Overview options={options} /><Settings options={options} /></DealerTestArea>));
    expect(await screen.findByText("Dealer: Example Motors Group")).toBeInTheDocument();
    expect(await screen.findByText(/^Settings: \d+$/)).toBeInTheDocument();
    expect(new Set(queryClient.getQueryCache().findAll({ queryKey: ["admin"] }).map((q) => q.queryHash)).size).toBe(2);
  });

  it("Forbidden_options_in_a_non_literal_object_have_no_effect: refetchInterval in dealer mode", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "dealerAdmin" });
    const { wrap } = setup();
    render(wrap(<DealerTestArea tenantId={dealerA}><Overview options={{ refetchInterval: 5, refetchIntervalInBackground: true }} /></DealerTestArea>));
    expect(await screen.findByText(/^Dealer: /)).toBeInTheDocument();
    await appSettled();
    expect(fake.requests).toHaveLength(1);
  });

  it("Forbidden_options_in_a_non_literal_object_have_no_effect: refetchOnMount always in view-as mode", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "operator", sessions: [liveSession(1)] });
    const { wrap } = setup();
    const tree = (shown: boolean) =>
      wrap(<ViewAsTestArea tenantId={dealerA} sessionId={fakeSessionId(1)}>{shown ? <Overview options={{ refetchOnMount: "always", staleTime: 0 }} /> : null}</ViewAsTestArea>);
    const view = render(tree(true));
    expect(await screen.findByText(/^Dealer: /)).toBeInTheDocument();
    view.rerender(tree(false));
    view.rerender(tree(true));
    await appSettled();
    expect(fake.requests).toHaveLength(1);
  });

  it("Forbidden_options_in_a_non_literal_object_have_no_effect: retry", async () => {
    let calls = 0;
    server.use(
      http.get("/api/admin/overview", () => {
        calls += 1;
        return HttpResponse.json({ type: "https://dealer-platform/errors/server-error", title: "Error", status: 500 }, { status: 500 });
      }),
    );
    const { wrap } = setup();
    render(wrap(<DealerTestArea tenantId={dealerA}><Overview options={{ retry: 6 }} /></DealerTestArea>));
    await appSettled();
    // The app's policy: the first try and two retries.
    expect(calls).toBe(3);
  });

  it("Query_defaults_for_the_area_have_no_effect_on_the_owned_options", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "operator", name: "Example Motors Group", sessions: [liveSession(1)] });
    const held = fake.hold("GET", "/api/admin/overview");
    const { wrap, queryClient } = setup();
    queryClient.setQueryDefaults(["admin"], {
      placeholderData: placeholder,
      queryKeyHashFn: () => "one hash for everything",
      refetchInterval: 5,
      refetchOnWindowFocus: "always",
      staleTime: 0,
      retry: 6,
      initialData: placeholder,
    });
    render(wrap(<ViewAsTestArea tenantId={dealerA} sessionId={fakeSessionId(1)}><Overview options={{}} /></ViewAsTestArea>));
    await held.arrived;
    expect(screen.getByText("Loading")).toBeInTheDocument();
    held.release();
    expect(await screen.findByText("Dealer: Example Motors Group")).toBeInTheDocument();
    await appSettled();
    expect(fake.requests).toHaveLength(1);
    const options = queryClient.getQueryCache().findAll({ queryKey: ["admin"] })[0]?.observers[0]?.options;
    expect(options).toMatchObject({ staleTime: 300_000, refetchOnWindowFocus: false, refetchOnReconnect: false, refetchInterval: false });
  });

  it("A_header_in_the_parameters_is_refused_in_dealer_mode_and_nothing_is_sent", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "dealerAdmin" });
    const { wrap } = setup();
    function Sneaky() {
      // As a mistaken screen might build it at run time; the type does not allow it.
      const params = { header: { "X-Impersonate-Tenant": dealerA } } as object as AdminReadParams<"/api/admin/overview">;
      const overview = useAdminQuery("/api/admin/overview", params);
      return <p>{overview.error === null ? "Waiting" : `Refused: ${overview.error.name}`}</p>;
    }
    render(wrap(<DealerTestArea tenantId={dealerA}><Sneaky /></DealerTestArea>));
    expect(await screen.findByText("Refused: ImpersonationHeaderError")).toBeInTheDocument();
    await appSettled();
    expect(fake.requests).toEqual([]);
  });
});

describe("the area layer's other rules", () => {
  it("Session_loss_is_reported_once_per_session", async () => {
    withFake({ tenantId: dealerA, caller: "operator", sessions: [liveSession(1, undefined, { expiresAt: "2026-12-10T14:00:00Z" })] });
    const losses = recordSessionLosses();
    const { wrap } = setup();
    render(
      wrap(
        <ViewAsTestArea tenantId={dealerA} sessionId={fakeSessionId(1)} onSessionLost={losses.onSessionLost}>
          <Overview options={{}} />
          <Settings options={{}} />
        </ViewAsTestArea>,
      ),
    );
    await appSettled();
    expect(losses.reasons).toEqual(["impersonation-expired"]);
  });

  it("A_settled_write_leaves_nothing_in_the_mutation_cache", async () => {
    withFake({ tenantId: dealerA, caller: "dealerAdmin" });
    const { wrap, queryClient } = setup();
    const calls: string[] = [];
    function Pending() {
      const variables = useMutationState({ select: (m) => m.state.variables });
      return <p>{`Kept: ${String(variables.length)}`}</p>;
    }
    const tree = (shown: boolean) =>
      wrap(<DealerTestArea tenantId={dealerA}>{shown ? <SaveSetting queryClient={queryClient} calls={calls} /> : null}<Pending /></DealerTestArea>);
    const view = render(tree(true));
    await userEvent.click(screen.getByRole("button", { name: "Save" }));
    await appSettled();
    expect(calls).toContain("hook onSuccess");
    view.rerender(tree(false));
    await vi.waitFor(() => {
      expect(screen.getByText("Kept: 0")).toBeInTheDocument();
    });
    expect(queryClient.getMutationCache().getAll()).toEqual([]);
  });
});
