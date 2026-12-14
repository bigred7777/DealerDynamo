import { focusManager, onlineManager, QueryClientProvider, type QueryClient } from "@tanstack/react-query";
import { act, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { StrictMode, type ReactNode } from "react";
import { MemoryRouter } from "react-router";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ImpersonationHeaderError } from "../../../api/impersonation";
import { toApiError } from "../../../api/problem";
import { createQueryClient } from "../../../api/queryClient";
import { AuthProvider } from "../../../app/AuthProvider";
import { DealerTestArea, ViewAsTestArea } from "../../../test/adminArea";
import { fakeAccountServer, fakeMe } from "../../../test/fakeAccount";
import { adminConnection, fakeAdminServer, fakeSessionId, liveSession, recordSessionLosses, type FakeAdminServer } from "../../../test/fixtures/admin";
import { fakeRooftopId } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { server } from "../../../test/server";
import { http } from "msw";
import { appSettled } from "../../../test/settled";
import { useAdminArea } from "./AdminAreaContext";
import { AdminAreaLeftError, adminKey, removeAdminQueries } from "./adminKeys";
import { DealerAdminProvider } from "./DealerAdminProvider";
import { useAdminMutation, NotWhileViewingError } from "./useAdminMutation";
import { useAdminOverview } from "./useAdminOverview";
import { useAdminQuery } from "./useAdminQuery";

const dealerA = "00000000-0000-4000-8000-00000000d001";
const dealerB = "00000000-0000-4000-8000-00000000d002";
const store = fakeRooftopId(1);
const session = fakeSessionId(1);
const sessionB = fakeSessionId(2);

function setup(): { queryClient: QueryClient; wrap: (ui: ReactNode) => ReactNode } {
  const queryClient = createQueryClient({ retryDelay: 0 });
  const wrap = (ui: ReactNode) => (
    <QueryClientProvider client={queryClient}>
      <MemoryRouter>{ui}</MemoryRouter>
    </QueryClientProvider>
  );
  return { queryClient, wrap };
}

const adminQueries = (queryClient: QueryClient) => queryClient.getQueryCache().findAll({ queryKey: ["admin"] });

/** Shows the dealer's name once read. */
function Overview() {
  const overview = useAdminOverview();
  return <p>{overview.data === undefined ? "Loading" : `Dealer: ${overview.data.name}`}</p>;
}

/** Reads the settings list too (a second allowed read). */
function Settings() {
  const settings = useAdminQuery("/api/settings", { query: { rooftopId: store } });
  return <p>{settings.data === undefined ? "Loading settings" : `Settings: ${String(settings.data.length)}`}</p>;
}

/** Changes a store's texting switch; `onSuccess` is the hook-level callback. */
function SaveSetting({ onSuccess }: { onSuccess?: () => void }) {
  const mutation = useAdminMutation({
    mutationFn: async (value: string, { api }) => {
      const { error, response } = await api.PUT("/api/settings/{key}", {
        params: { path: { key: "sms.enabled" } },
        body: { rooftopId: store, value },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    ...(onSuccess === undefined ? {} : { onSuccess }),
  });
  return (
    <button
      type="button"
      onClick={() => {
        mutation.mutate("false");
      }}
    >
      Save
    </button>
  );
}

/** Writes the area may not make while viewing: the clear and the key write. Reports how each ended. */
function ForbiddenWrites({ onOutcome }: { onOutcome: (outcome: unknown) => void }) {
  const clear = useAdminMutation({
    mutationFn: async (_: null, { api }) => {
      await api.DELETE("/api/settings/{key}", { params: { path: { key: "sms.enabled" }, query: { rooftopId: store }, header: { "If-Match": '"AAAA"' } } });
    },
  });
  const keys = useAdminMutation({
    mutationFn: async (_: null, { api }) => {
      await api.PUT("/api/admin/connections/{connectionId}/secret", {
        params: { path: { connectionId: adminConnection(1).id }, header: { "If-Match": '"AAAA"' } },
        body: { credentials: { twilioAuthToken: "test-token-not-real" } },
      });
    },
  });
  // The six People writes (user management, and the two-factor reset): none is on the allow-list, so none leaves the browser while viewing as the dealer.
  const person = "00000000-0000-4000-8000-0000000f0002";
  const people = useAdminMutation({
    mutationFn: async (_: null, { api }) => {
      const outcomes = await Promise.allSettled([
        api.POST("/api/admin/people", { body: { email: "sam.example@example.com", displayName: "Sam Example", administrator: true, assignments: [] } }),
        api.PUT("/api/admin/people/{id}", { params: { path: { id: person } }, body: { displayName: "Sam Example", administrator: true, assignments: [] } }),
        api.POST("/api/admin/people/{id}/invitation", { params: { path: { id: person } } }),
        api.POST("/api/admin/people/{id}/deactivate", { params: { path: { id: person } } }),
        api.POST("/api/admin/people/{id}/reactivate", { params: { path: { id: person } } }),
        api.POST("/api/admin/people/{id}/two-factor-reset", { params: { path: { id: person } } }),
      ]);
      throw outcomes.every((o) => o.status === "rejected" && o.reason instanceof NotWhileViewingError) ? new NotWhileViewingError() : new Error("A People write was not refused.");
    },
  });
  return (
    <>
      <button type="button" onClick={() => void people.mutateAsync(null).then(onOutcome, onOutcome)}>
        People
      </button>
      <button type="button" onClick={() => void clear.mutateAsync(null).then(onOutcome, onOutcome)}>
        Clear
      </button>
      <button type="button" onClick={() => void keys.mutateAsync(null).then(onOutcome, onOutcome)}>
        Keys
      </button>
    </>
  );
}

function withFake(options: Parameters<typeof fakeAdminServer>[0]): FakeAdminServer {
  const fake = fakeAdminServer(options);
  server.use(...fake.handlers);
  return fake;
}

const viewAs = (tenantId = dealerA, sessionId = session) => withFake({ tenantId, caller: "operator", name: `Example Dealer ${tenantId.slice(-1)}`, sessions: [liveSession(Number(sessionId.slice(-1)))] });

afterEach(() => {
  focusManager.setFocused(undefined);
  onlineManager.setOnline(true);
});

describe("dealer mode", () => {
  it("Dealer_mode_sends_no_impersonation_headers", async () => {
    const account = fakeAccountServer({ kind: "dealerUser", session: "full" });
    server.use(...account.handlers);
    const fake = withFake({ tenantId: fakeMe.tenantId, caller: "dealerAdmin", name: "Example Motors Group" });
    const { wrap } = setup();
    function Area() {
      const area = useAdminArea();
      return <p>{`Mode: ${area.mode}, keys: ${String(area.canEnterKeys)}, clear: ${String(area.canClearStoreValues)}, people: ${String(area.canManagePeople)}`}</p>;
    }
    render(
      wrap(
        <AuthProvider>
          <DealerAdminProvider>
            <Area />
            <Overview />
            <SaveSetting />
          </DealerAdminProvider>
        </AuthProvider>,
      ),
    );
    expect(await screen.findByText("Dealer: Example Motors Group")).toBeInTheDocument();
    expect(screen.getByText("Mode: dealer, keys: true, clear: true, people: true")).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: "Save" }));
    await vi.waitFor(() => {
      expect(fake.requests.map((r) => `${r.method} ${r.path}`)).toEqual(["GET /api/admin/overview", "PUT /api/settings/sms.enabled"]);
    });
    expect(fake.impersonatedRequests()).toEqual([]);
  });

  it("A dealer may clear a store's value; a screen may not add an impersonation header itself", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "dealerAdmin" });
    const { wrap } = setup();
    const outcomes: unknown[] = [];
    function Sneaky() {
      const mutation = useAdminMutation({
        mutationFn: async (_: null, { api }) => {
          const header = { "If-Match": '"AAAA"', ["x-impersonate-tenant"]: dealerA } as { "If-Match": string };
          await api.DELETE("/api/settings/{key}", { params: { path: { key: "sms.enabled" }, query: { rooftopId: store }, header } });
        },
      });
      return (
        <button type="button" onClick={() => void mutation.mutateAsync(null).then(() => outcomes.push("sent"), (e: unknown) => outcomes.push(e))}>
          Sneak
        </button>
      );
    }
    render(
      wrap(
        <DealerTestArea tenantId={dealerA}>
          <ForbiddenWrites onOutcome={(o) => outcomes.push(o)} />
          <Sneaky />
        </DealerTestArea>,
      ),
    );
    await userEvent.click(screen.getByRole("button", { name: "Clear" }));
    await vi.waitFor(() => {
      expect(outcomes).toHaveLength(1);
    });
    expect(fake.requests.map((r) => `${r.method} ${r.path}`)).toEqual(["DELETE /api/settings/sms.enabled"]);
    await userEvent.click(screen.getByRole("button", { name: "Sneak" }));
    await vi.waitFor(() => {
      expect(outcomes[1]).toBeInstanceOf(ImpersonationHeaderError);
    });
    expect(fake.requests).toHaveLength(1);
  });
});

describe("view-as mode", () => {
  it("View_as_mode_sends_both_on_allowed_requests", async () => {
    const fake = viewAs();
    const { wrap } = setup();
    render(
      wrap(
        <ViewAsTestArea tenantId={dealerA} sessionId={session}>
          <Overview />
          <Settings />
          <SaveSetting />
        </ViewAsTestArea>,
      ),
    );
    expect(await screen.findByText("Dealer: Example Dealer 1")).toBeInTheDocument();
    expect(await screen.findByText(/^Settings: \d+$/)).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: "Save" }));
    await vi.waitFor(() => {
      expect(fake.requests).toHaveLength(3);
    });
    expect(fake.requests.map((r) => [r.method, r.path, r.tenantHeader, r.sessionHeader]).sort()).toEqual([
      ["GET", "/api/admin/overview", dealerA, session],
      ["GET", "/api/settings", dealerA, session],
      ["PUT", "/api/settings/sms.enabled", dealerA, session],
    ]);
    expect(fake.settingRows()).toEqual([expect.objectContaining({ key: "sms.enabled", value: "false" })]);
  });

  it("View_as_reads_do_not_refetch_on_focus_or_poll", async () => {
    const fake = viewAs();
    const { wrap, queryClient } = setup();
    render(wrap(<ViewAsTestArea tenantId={dealerA} sessionId={session}><Overview /></ViewAsTestArea>));
    expect(await screen.findByText("Dealer: Example Dealer 1")).toBeInTheDocument();
    const [query] = adminQueries(queryClient);
    // Marked stale, so only the refetch settings can hold a refetch back.
    act(() => {
      void queryClient.invalidateQueries({ queryKey: ["admin"], refetchType: "none" });
      focusManager.setFocused(false);
      focusManager.setFocused(true);
      onlineManager.setOnline(false);
      onlineManager.setOnline(true);
    });
    await appSettled();
    expect(fake.requests).toHaveLength(1);
    const options = query?.observers[0]?.options;
    expect(options).toMatchObject({ staleTime: 300_000, refetchOnWindowFocus: false, refetchOnReconnect: false, refetchInterval: false });
  });

  it("A_write_outside_the_allow_list_in_view_as_mode_is_not_sent", async () => {
    const fake = viewAs();
    const sent: string[] = [];
    const listener = ({ request }: { request: Request }) => sent.push(`${request.method} ${new URL(request.url).pathname}`);
    server.events.on("request:start", listener);
    const { wrap } = setup();
    const outcomes: unknown[] = [];
    function Rights() {
      const area = useAdminArea();
      return (
        <p>{`keys: ${String(area.canEnterKeys)}, settings: ${String(area.canChangeSettings)}, clear: ${String(area.canClearStoreValues)}, people: ${String(area.canManagePeople)}`}</p>
      );
    }
    render(
      wrap(
        <ViewAsTestArea tenantId={dealerA} sessionId={session}>
          <Rights />
          <ForbiddenWrites onOutcome={(o) => outcomes.push(o)} />
        </ViewAsTestArea>,
      ),
    );
    expect(screen.getByText("keys: false, settings: true, clear: false, people: false")).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: "Clear" }));
    await userEvent.click(screen.getByRole("button", { name: "Keys" }));
    await userEvent.click(screen.getByRole("button", { name: "People" }));
    await vi.waitFor(() => {
      expect(outcomes).toHaveLength(3);
    });
    server.events.removeListener("request:start", listener);
    expect(outcomes.every((o) => o instanceof NotWhileViewingError)).toBe(true);
    // Nothing reached the network, not even an antiforgery token request.
    expect(sent).toEqual([]);
    expect(fake.requests).toEqual([]);
  });

  it("A_session_end_refusal_reports_the_reason_and_is_not_retried", async () => {
    const fake = withFake({ tenantId: dealerA, caller: "operator", sessions: [liveSession(1, undefined, { endedAt: "2026-12-10T14:59:00Z" })] });
    const losses = recordSessionLosses();
    const { wrap } = setup();
    render(
      wrap(
        <ViewAsTestArea tenantId={dealerA} sessionId={session} onSessionLost={losses.onSessionLost}>
          <Overview />
          <SaveSetting />
        </ViewAsTestArea>,
      ),
    );
    await vi.waitFor(() => {
      expect(losses.reasons).toEqual(["impersonation-ended"]);
    });
    await userEvent.click(screen.getByRole("button", { name: "Save" }));
    await appSettled();
    // Reported once per session, however many requests were refused.
    expect(losses.reasons).toEqual(["impersonation-ended"]);
    expect(fake.requests.map((r) => `${r.method} ${r.path}`)).toEqual(["GET /api/admin/overview", "PUT /api/settings/sms.enabled"]);
  });
});

describe("retries", () => {
  // Each impersonated request is audited on the server: in view-as mode a failed read is tried once, and "Try again" is the retry.
  it.each([
    ["viewAs", 1],
    ["dealer", 3],
  ] as const)("A_503_in_%s_mode_makes_%i_requests", async (mode, expected) => {
    let calls = 0;
    server.use(
      http.get("/api/admin/overview", () => {
        calls += 1;
        return problemResponse(503, "unavailable", "Unavailable.");
      }),
    );
    const { wrap } = setup();
    function Probe() {
      const overview = useAdminOverview();
      return <p>{overview.isError ? "Failed" : "Loading"}</p>;
    }
    render(
      wrap(
        mode === "viewAs" ? (
          <ViewAsTestArea tenantId={dealerA} sessionId={session}>
            <Probe />
          </ViewAsTestArea>
        ) : (
          <DealerTestArea tenantId={dealerA}>
            <Probe />
          </DealerTestArea>
        ),
      ),
    );
    expect(await screen.findByText("Failed")).toBeInTheDocument();
    await appSettled();
    expect(calls).toBe(expected);
  });
});

describe("the area's cached data", () => {
  it("Leaving_the_area_removes_its_cached_data: leaving", async () => {
    viewAs();
    const { wrap, queryClient } = setup();
    const view = render(wrap(<ViewAsTestArea tenantId={dealerA} sessionId={session}><Overview /></ViewAsTestArea>));
    expect(await screen.findByText("Dealer: Example Dealer 1")).toBeInTheDocument();
    expect(adminQueries(queryClient)).toHaveLength(1);
    view.rerender(wrap(<p>Staff console</p>));
    await act(async () => {
      await Promise.resolve();
    });
    expect(adminQueries(queryClient)).toEqual([]);
  });

  it("Leaving_the_area_removes_its_cached_data: dealer A to dealer B", async () => {
    viewAs(dealerA, session);
    const fakeB = withFake({ tenantId: dealerB, caller: "operator", name: "Example Dealer 2", sessions: [liveSession(2)] });
    const { wrap, queryClient } = setup();
    const view = render(wrap(<ViewAsTestArea tenantId={dealerA} sessionId={session}><Overview /></ViewAsTestArea>));
    expect(await screen.findByText("Dealer: Example Dealer 1")).toBeInTheDocument();
    view.rerender(wrap(<ViewAsTestArea tenantId={dealerB} sessionId={sessionB}><Overview /></ViewAsTestArea>));
    // Dealer B's page loads (its fresh query was not removed with A's) and nothing of A shows or stays.
    expect(await screen.findByText("Dealer: Example Dealer 2")).toBeInTheDocument();
    expect(screen.queryByText("Dealer: Example Dealer 1")).not.toBeInTheDocument();
    await appSettled();
    expect(adminQueries(queryClient).map((q) => q.queryKey.slice(0, 4))).toEqual([["admin", "viewAs", dealerB, sessionB]]);
    expect(fakeB.requests).toHaveLength(1);
  });

  it("Leaving_the_area_removes_its_cached_data: StrictMode's double mount keeps the data and fetches once", async () => {
    const fake = viewAs();
    const started: string[] = [];
    const listener = ({ request }: { request: Request }) => started.push(new URL(request.url).pathname);
    server.events.on("request:start", listener);
    const { wrap, queryClient } = setup();
    render(
      <StrictMode>
        {wrap(<ViewAsTestArea tenantId={dealerA} sessionId={session}><Overview /></ViewAsTestArea>)}
      </StrictMode>,
    );
    expect(await screen.findByText("Dealer: Example Dealer 1")).toBeInTheDocument();
    await appSettled();
    server.events.removeListener("request:start", listener);
    // One request reached the network (none cancelled and sent again), and the cached query holds its answer.
    expect(started).toEqual(["/api/admin/overview"]);
    expect(fake.requests).toHaveLength(1);
    expect(adminQueries(queryClient).map((q) => q.state.data)).toEqual([expect.objectContaining({ name: "Example Dealer 1" })]);
  });

  it("Leaving_the_area_removes_its_cached_data: a read answering after removal is dropped", async () => {
    const fake = viewAs();
    const held = fake.hold("GET", "/api/admin/overview");
    const { wrap, queryClient } = setup();
    const view = render(wrap(<ViewAsTestArea tenantId={dealerA} sessionId={session}><Overview /></ViewAsTestArea>));
    await held.arrived;
    view.rerender(wrap(<p>Staff console</p>));
    await act(async () => {
      await Promise.resolve();
    });
    held.release();
    await appSettled();
    expect(adminQueries(queryClient)).toEqual([]);
  });

  it("Leaving_the_area_removes_its_cached_data: a read answering after removal is refused by the area's own check", async () => {
    // Removal cancels a query and aborts its request, so in the app nothing can land. This drives the query function itself with
    // a signal nobody aborts, as if TanStack Query had not cancelled it: the answer, here a session end refusal, lands after the
    // area was left and must be refused, without reporting the session as lost.
    const fake = withFake({ tenantId: dealerA, caller: "operator", sessions: [liveSession(1)] });
    const losses = recordSessionLosses();
    const { wrap, queryClient } = setup();
    const view = render(
      wrap(<ViewAsTestArea tenantId={dealerA} sessionId={session} onSessionLost={losses.onSessionLost}><Overview /></ViewAsTestArea>),
    );
    expect(await screen.findByText(/^Dealer: /)).toBeInTheDocument();
    const queryFn = adminQueries(queryClient)[0]?.options.queryFn;
    if (typeof queryFn !== "function") throw new Error("No query function.");
    fake.endSession(session);
    const held = fake.hold("GET", "/api/admin/overview");
    const late = Promise.resolve(queryFn({ signal: new AbortController().signal, queryKey: [], meta: undefined, client: queryClient }));
    await held.arrived;
    view.rerender(wrap(<p>Staff console</p>));
    await act(async () => {
      await Promise.resolve();
    });
    held.release();
    await expect(late).rejects.toBeInstanceOf(AdminAreaLeftError);
    expect(losses.reasons).toEqual([]);
  });

  it("Leaving_the_area_removes_its_cached_data: a write answering after removal writes nothing back", async () => {
    const fake = viewAs();
    const held = fake.hold("PUT", "/api/settings/sms.enabled");
    const { wrap, queryClient } = setup();
    const onSuccess = vi.fn(() => {
      queryClient.setQueryData(adminKey({ mode: "viewAs", tenantId: dealerA, sessionId: session }, "written"), "late");
    });
    const view = render(wrap(<ViewAsTestArea tenantId={dealerA} sessionId={session}><SaveSetting onSuccess={onSuccess} /></ViewAsTestArea>));
    await userEvent.click(screen.getByRole("button", { name: "Save" }));
    await held.arrived;
    view.rerender(wrap(<p>Staff console</p>));
    await act(async () => {
      await Promise.resolve();
    });
    held.release();
    await appSettled();
    expect(onSuccess).not.toHaveBeenCalled();
    expect(adminQueries(queryClient)).toEqual([]);
  });

  it("Leaving_the_area_removes_its_cached_data: stopping removes every area query", async () => {
    viewAs();
    const { wrap, queryClient } = setup();
    const view = render(wrap(<ViewAsTestArea tenantId={dealerA} sessionId={session}><Overview /></ViewAsTestArea>));
    expect(await screen.findByText("Dealer: Example Dealer 1")).toBeInTheDocument();
    view.rerender(wrap(<p>Staff console</p>));
    removeAdminQueries(queryClient);
    expect(adminQueries(queryClient)).toEqual([]);
    await waitFor(() => {
      expect(screen.getByText("Staff console")).toBeInTheDocument();
    });
  });
});
