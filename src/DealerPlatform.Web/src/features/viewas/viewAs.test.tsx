import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { StrictMode } from "react";
import { useNavigate } from "react-router";
import { AppRoutes } from "../../app/App";
import { AuthProvider } from "../../app/AuthProvider";
import { renderWithProviders } from "../../test/render";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { sessionChannelName } from "../../app/AuthProvider";
import { paths, routePatterns } from "../../app/paths";
import { RequireStaff } from "../../app/RequireStaff";
import { routes } from "../../app/routes";
import { useAuth } from "../../app/useAuth";
import { declareNoChat, declareNoOpsChat, expectNoChatRequests } from "../../test/chatSilence";
import { fakeAccountServer } from "../../test/fakeAccount";
import { fakeRealtime } from "../../test/fakeRealtime";
import { adminConnection, fakeAdminServer, fakeSessionId, liveSession, type AdminEntitlement, type SessionFixture } from "../../test/fixtures/admin";
import { fakePersonId } from "../../test/fixtures/people";
import { anyDealerOnboarding } from "../../test/fixtures/onboarding";
import { fakeDealer, fakeRooftopId, fakeServerNow, fakeTenantList, tenantDetail, tenantSummary } from "../../test/fixtures/tenants";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { appSettled } from "../../test/settled";
import { manualClock, type ManualClock } from "../../test/viewAsClock";
import { DealerLayout } from "../dealers/DealerLayout";
import { DealerListPage } from "../dealers/DealerListPage";
import { forgetViewAsSessions, isRemembered } from "./sessionStore";
import { ViewAsRoute } from "./ViewAsRoute";

const tenantId = "00000000-0000-4000-8000-00000000d001";
const otherId = "00000000-0000-4000-8000-00000000d002";
const name = "Harbor Example Motors";
const north = { rooftopId: fakeRooftopId(1), name: "Example Motors North" };
const mine = fakeSessionId(1);
const period = (key: string, value: string): AdminEntitlement => ({ key, value, rooftopId: null, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null });
const contract = [period("sms.included", "true"), period("email.included", "true")];
const minutes = (n: number) => new Date(fakeServerNow.getTime() + n * 60_000).toISOString();

const notices = {
  "impersonation-expired": `Viewing as ${name} has ended because its time ran out.`,
  "impersonation-ended": `Viewing as ${name} was ended, in another tab or by another staff member.`,
  "tenant-closed": `Viewing as ${name} has ended because the dealer was closed.`,
  "impersonation-invalid": `Viewing as ${name} has ended because the view is no longer valid.`,
} as const;

/** The staff dealer list answering with this one dealer. */
function fakeTenantListHandler() {
  return [fakeTenantList([tenantSummary({ id: tenantId, name, status: "Active" })]).handler];
}

/** Test-only navigation from outside the pages (an address typed, a link elsewhere). */
function GoTo({ to }: { to: string }) {
  const navigate = useNavigate();
  return (
    <button type="button" onClick={() => void navigate(to)}>
      {`Test go to ${to}`}
    </button>
  );
}

function SignOut() {
  const auth = useAuth();
  return (
    <button type="button" onClick={() => void auth.signOut()}>
      Test sign out
    </button>
  );
}

interface Setup {
  route: string;
  sessions?: SessionFixture[];
  status?: "Trial" | "Active" | "Suspended" | "Closed";
  /** Minutes the server's clock is ahead of the browser's. */
  skew?: number;
  extra?: string[];
}

interface Rig {
  clock: ManualClock;
  shift: { minutes: number };
  fake: ReturnType<typeof fakeAdminServer>;
  dealer: ReturnType<typeof fakeDealer>;
  app: ReturnType<typeof renderApp>;
  user: ReturnType<typeof userEvent.setup>;
  sent: { method: string; path: string; tenant: string | null; session: string | null }[];
}

const recorders: (() => void)[] = [];
// Staff viewing as a dealer never reach chat: every test here fails on any request to /api/chat, and on any read of the staff
// console's own dealer chat (the inbox count, a conversation) made while the address is under /view-as: from the start form, loading
// and not-found frames to the area itself. (The staff pages a test passes through on its way, such as the dealer list, read the count.)
let appLocation: (() => string) | undefined;
beforeEach(() => {
  appLocation = undefined;
  declareNoChat();
  declareNoOpsChat(() => appLocation?.().toLowerCase().startsWith("/view-as") === true);
});
afterEach(() => {
  for (const stop of recorders.splice(0)) stop();
  vi.restoreAllMocks();
});

function table(clock: ManualClock) {
  let next = withRouteElement(
    routes,
    routePatterns.viewAs,
    <RequireStaff>
      <ViewAsRoute clock={clock} />
    </RequireStaff>,
  );
  next = withRouteElement(next, routePatterns.dealer, <DealerLayout today={fakeServerNow} viewAsClock={clock} />);
  next = withRouteElement(next, routePatterns.dealers, <DealerListPage today={fakeServerNow} viewAsClock={clock} />);
  // The texting tab's own page (the onboarding wizard) is not under test: it replaces the address with its step, which would hide
  // whether the notice clears its own router state.
  next = withRouteElement(next, `${routePatterns.dealer}/texting`, <p>Texting tab</p>);
  return next;
}

function setup({ route, sessions = [], status = "Active", skew = 0, extra = [] }: Setup): Rig {
  const clock = manualClock();
  const shift = { minutes: skew };
  const serverNow = () => new Date(clock.now().getTime() + shift.minutes * 60_000);
  const account = fakeAccountServer({ kind: "staff", session: "full" });
  const fake = fakeAdminServer({
    tenantId,
    caller: "operator",
    name,
    status,
    sessions,
    now: serverNow,
    rooftops: [north],
    entitlements: contract,
    connections: [adminConnection(1)],
    channels: [
      { channel: "Sms", accountMode: "DealerOwned", live: false },
      { channel: "Email", accountMode: "Managed", live: false },
    ],
  });
  const dealer = fakeDealer(tenantDetail({ id: tenantId, name, status }), { now: serverNow });
  server.use(...account.handlers, ...fake.handlers, ...dealer.handlers, ...anyDealerOnboarding());
  const sent: Rig["sent"] = [];
  const listener = ({ request }: { request: Request }) => {
    sent.push({
      method: request.method,
      path: new URL(request.url).pathname,
      tenant: request.headers.get("X-Impersonate-Tenant"),
      session: request.headers.get("X-Impersonation-Session"),
    });
  };
  server.events.on("request:start", listener);
  recorders.push(() => { server.events.removeListener("request:start", listener); });
  // Until the router exists, the address is the one the test starts at.
  appLocation = () => route;
  const app = renderApp(
    route,
    <>
      {extra.map((to) => (
        <GoTo key={to} to={to} />
      ))}
      <SignOut />
    </>,
    { routes: table(clock) },
  );
  appLocation = () => app.location();
  return { clock, shift, fake, dealer, app, user: userEvent.setup(), sent };
}

const banner = () => screen.getByRole("region", { name: "Viewing as the dealer" });
const findBanner = () => screen.findByRole("region", { name: "Viewing as the dealer" });
const toasts = () => within(screen.getByRole("region", { name: "Notifications" }));
const announcer = () => screen.getByTestId("view-as-announcer");
const viewButton = () => screen.findByRole("button", { name: `View as dealer admin, ${name}` });
const listReads = (rig: Rig) => rig.sent.filter((r) => r.method === "GET" && r.path.endsWith("/impersonation")).length;
const starts = (rig: Rig) => rig.sent.filter((r) => r.method === "POST" && r.path.endsWith("/impersonation")).length;
const areaRequests = (rig: Rig) => rig.sent.filter((r) => r.path.startsWith("/api/admin") || r.path.startsWith("/api/settings"));
const adminQueries = (rig: Rig) => rig.app.queryClient.getQueryCache().findAll({ queryKey: ["admin"] });
/** Lets the view settle (every request answered), then moves the clock. `settle: false` while a request is held on purpose. */
const advance = async (clock: ManualClock, ms: number, { settle = true }: { settle?: boolean } = {}) => {
  if (settle) {
    await act(async () => {
      await appSettled();
    });
  }
  await act(async () => {
    clock.advance(ms);
    await Promise.resolve();
  });
};
const tick = async () => {
  await act(async () => {
    await appSettled();
  });
};
/** The banner names the dealer once the area's overview has arrived. */
const nameShown = async () => {
  await findBanner();
  await waitFor(() => {
    expect(banner()).toHaveTextContent(`You are viewing as ${name}' administrator.`);
  });
};
const settingsAt = paths.viewAs(tenantId).settings + `?store=${north.rooftopId}`;
const panel = () => screen.getByRole("region", { name: /^(Change|Stop using|Remove) / });
const senderRow = () => {
  const rows = within(screen.getByRole("table", { name: "Texting" }))
    .getAllByRole("row")
    .filter((r) => within(r).queryByRole("rowheader")?.firstElementChild?.textContent === "Texting sender name");
  return rows[0] as HTMLElement;
};

async function openDialog(rig: Rig) {
  await rig.user.click(await viewButton());
  return within(await screen.findByRole("dialog", { name: `View ${name} as dealer admin` }));
}

describe("starting a view", () => {
  it("The_app_s_own_view_as_route_never_reaches_chat", async () => {
    // The app's real route table (not this file's `table()`), so the view-as element routes.tsx mounts is the one under test.
    server.use(
      ...fakeAccountServer({ kind: "staff", session: "full" }).handlers,
      ...fakeAdminServer({
        tenantId,
        caller: "operator",
        name,
        sessions: [liveSession(1)],
        rooftops: [north],
        entitlements: contract,
        connections: [adminConnection(1)],
        channels: [{ channel: "Sms", accountMode: "DealerOwned", live: false }],
      }).handlers,
      ...fakeDealer(tenantDetail({ id: tenantId, name, status: "Active" })).handlers,
      ...anyDealerOnboarding(),
    );
    const app = renderApp(paths.viewAs(tenantId).overview);
    expect(await screen.findByRole("region", { name: "Viewing as the dealer" })).toBeInTheDocument();
    expect(await screen.findByRole("heading", { level: 1, name: "Overview" })).toBeInTheDocument();
    const user = userEvent.setup();
    for (const label of ["Usage", "History", "Overview"]) {
      await user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: label }));
      expect(await screen.findByRole("heading", { level: 1, name: label })).toBeInTheDocument();
      expect(within(screen.getByRole("navigation", { name: "Main menu" })).queryByRole("link", { name: /Chat/ })).not.toBeInTheDocument();
    }
    await act(async () => {
      await appSettled();
    });
    expectNoChatRequests();
    expect(app.queryClient.getQueryCache().findAll({ queryKey: ["chat"] })).toHaveLength(0);
    expect(screen.queryByText(/Chat/)).not.toBeInTheDocument();
  });

  it("No_chat_entry_while_viewing_as_the_dealer", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await nameShown();
    const menu = screen.getByRole("navigation", { name: "Main menu" });
    expect(within(menu).getAllByRole("listitem")).toHaveLength(8);
    expect(within(menu).queryByRole("link", { name: /Chat/ })).not.toBeInTheDocument();
    expect(screen.queryByText(/Chat/)).not.toBeInTheDocument();
    expect(rig.app.queryClient.getQueryCache().findAll({ queryKey: ["chat"] })).toHaveLength(0);
  });

  it("No_heartbeat_and_no_chat_request_while_viewing_as_the_dealer", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await nameShown();
    for (const label of ["Usage", "History", "Overview"]) {
      await rig.user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: label }));
      expect(await screen.findByRole("heading", { level: 1, name: label })).toBeInTheDocument();
    }
    await act(async () => {
      await appSettled();
    });
    expect(rig.sent.filter((r) => r.path.startsWith("/api/chat"))).toEqual([]);
    expect(rig.app.queryClient.getQueryCache().findAll({ queryKey: ["chat"] })).toHaveLength(0);
  });

  it("No_dealer_chat_while_viewing_as", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await nameShown();
    const menu = () => screen.getByRole("navigation", { name: "Main menu" });
    expect(within(menu()).queryByRole("link", { name: /Dealer chat/ })).not.toBeInTheDocument();
    // A support message of any dealership still reaches the staff connection: nothing listens for it here.
    act(() => {
      fakeRealtime().emit("support", { tenantId, seq: 1 });
    });
    await rig.user.click(within(menu()).getByRole("link", { name: "Usage" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Usage" })).toBeInTheDocument();
    await act(async () => {
      await appSettled();
    });
    expect(within(menu()).queryByRole("link", { name: /Dealer chat/ })).not.toBeInTheDocument();
    expect(rig.sent.filter((r) => r.path.includes("/chat"))).toEqual([]);
    expect(rig.app.queryClient.getQueryCache().findAll({ queryKey: ["chat"] })).toHaveLength(0);
  });

  it("No_dealer_chat_on_the_view_as_start_page", async () => {
    // No view yet: the start form opens inside the staff frame, still without anything of chat.
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [] });
    expect(await screen.findByRole("heading", { level: 1, name: `View ${name} as dealer admin` })).toBeInTheDocument();
    const menu = screen.getByRole("navigation", { name: "Main menu" });
    expect(within(menu).getAllByRole("link").map((link) => link.textContent)).toEqual(["Dealers"]);
    await act(async () => {
      await appSettled();
    });
    expect(rig.sent.filter((r) => r.path.includes("/chat"))).toEqual([]);
    expect(rig.app.queryClient.getQueryCache().findAll({ queryKey: ["chat"] })).toHaveLength(0);
  });

  it("No_dealer_chat_in_the_view_as_loading_and_not_found_frames_or_a_deeper_start_form", async () => {
    const onlyDealers = () => {
      expect(within(screen.getByRole("navigation", { name: "Main menu" })).getAllByRole("link").map((link) => link.textContent)).toEqual(["Dealers"]);
    };
    // The frame while the open sessions are read.
    const first = setup({ route: paths.viewAs(tenantId).overview, sessions: [] });
    const held = first.fake.hold("GET", `/ops/tenants/${tenantId}/impersonation`);
    expect(await screen.findByText("Opening the view")).toBeInTheDocument();
    onlyDealers();
    held.release();
    expect(await screen.findByRole("heading", { level: 1, name: `View ${name} as dealer admin` })).toBeInTheDocument();
    await tick();
    first.app.unmount();

    // An address whose id is not a dealer id: the not-found page in the staff frame.
    const second = setup({ route: "/view-as/not-a-dealer/overview" });
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    onlyDealers();
    await tick();
    second.app.unmount();

    // The bare prefix, with or without the slash, in any case (the router matches it so): the not-found page, and no chat.
    for (const route of ["/view-as", "/view-as/", "/VIEW-AS"]) {
      const bare = setup({ route });
      expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
      onlyDealers();
      await tick();
      expect(bare.sent.filter((r) => r.path.includes("/chat"))).toEqual([]);
      bare.app.unmount();
    }

    // The start form opened on a deeper page of the area, with no session.
    const third = setup({ route: paths.viewAs(tenantId).providers, sessions: [] });
    expect(await screen.findByRole("heading", { level: 1, name: `View ${name} as dealer admin` })).toBeInTheDocument();
    onlyDealers();
    act(() => {
      fakeRealtime().emit("support", { tenantId, seq: 1 });
    });
    await tick();
    expect(third.sent.filter((r) => r.path.includes("/chat"))).toEqual([]);
  });

  it("Viewing_as_a_dealer_keeps_only_the_staff_connection", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await nameShown();
    await rig.user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Usage" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Usage" })).toBeInTheDocument();
    await tick();
    expect(fakeRealtime().openUrls()).toEqual(["/hubs/staff"]);
    expect(fakeRealtime().starts.map((s) => s.url)).toEqual(["/hubs/staff"]);
  });

  it("Start_needs_a_reason_and_opens_the_dealers_area", async () => {
    const rig = setup({ route: paths.dealer(tenantId) });
    const dialog = await openDialog(rig);
    expect(dialog.getByText("You will see exactly what this dealer's administrator sees. What you change is recorded as staff acting for the dealer.")).toBeInTheDocument();
    await rig.user.click(await dialog.findByRole("button", { name: "Start viewing" }));
    expect(await dialog.findByText("Enter a reason.")).toBeInTheDocument();
    expect(starts(rig)).toBe(0);
    await rig.user.type(dialog.getByLabelText(/Reason/), "The dealer asked for help with sending hours");
    await rig.user.click(dialog.getByRole("button", { name: "Start viewing" }));
    await waitFor(() => {
      expect(rig.app.location()).toBe(paths.viewAs(tenantId).overview);
    });
    await findBanner();
    await waitFor(() => {
      expect(banner()).toHaveTextContent(`You are viewing as ${name}' administrator. Changes are recorded as staff acting for the dealer.`);
    });
    expect(rig.fake.sessions()).toEqual([expect.objectContaining({ reason: "The dealer asked for help with sending hours", mine: true })]);
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1, name: "Overview" })).toHaveFocus();
    });
    expect(screen.queryByRole("link", { name: "Dealers" })).not.toBeInTheDocument();
    const started = rig.fake.sessions()[0]?.sessionId;
    expect(areaRequests(rig).every((r) => r.tenant === tenantId && r.session === started)).toBe(true);
    expect(starts(rig)).toBe(1);
  });

  it("Closed_dealer_has_no_view_as", async () => {
    const list = fakeTenantList([tenantSummary({ id: tenantId, name, status: "Active" }), tenantSummary({ id: otherId, name: "Closed Example Cars", status: "Closed" })]);
    server.use(list.handler);
    const rig = setup({ route: `${paths.dealers}?closed=1`, status: "Closed", extra: [paths.dealer(tenantId)] });
    // R1: the dealer list's Actions column offers it for open dealers only.
    expect(await screen.findByRole("button", { name: `View as dealer admin, ${name}` })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "View as dealer admin, Closed Example Cars" })).not.toBeInTheDocument();
    // The dealer page of a Closed dealer: no entry, and a line saying why.
    await rig.user.click(screen.getByRole("button", { name: `Test go to ${paths.dealer(tenantId)}` }));
    expect(await screen.findByText(/no one can view it as the dealer/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /^View as dealer admin/ })).not.toBeInTheDocument();
  });

  it("Closed_dealer_address_says_why_and_starts_nothing", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, status: "Closed" });
    expect(await screen.findByText("Closing cannot be undone, so no one can view it as the dealer.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Start viewing" })).not.toBeInTheDocument();
    expect(areaRequests(rig)).toEqual([]);
  });

  it("Double_press_on_start_sends_one_request", async () => {
    const rig = setup({ route: paths.dealer(tenantId) });
    const dialog = await openDialog(rig);
    await rig.user.type(await dialog.findByLabelText(/Reason/), "Help");
    const held = rig.fake.hold("POST", `/ops/tenants/${tenantId}/impersonation`);
    const start = dialog.getByRole("button", { name: "Start viewing" });
    await rig.user.dblClick(start);
    await rig.user.type(dialog.getByLabelText(/Reason/), "{Enter}");
    await held.arrived;
    held.release();
    await findBanner();
    expect(starts(rig)).toBe(1);
    expect(rig.fake.sessions()).toHaveLength(1);
  });

  it("An_open_session_offers_carry_on_instead_of_a_new_reason", async () => {
    const rig = setup({ route: paths.dealer(tenantId), sessions: [liveSession(1)] });
    const dialog = await openDialog(rig);
    expect(await dialog.findByRole("button", { name: "Carry on viewing" })).toBeInTheDocument();
    expect(dialog.queryByLabelText(/Reason/)).not.toBeInTheDocument();
    expect(dialog.getByText(/You already have an open view of Harbor Example Motors, until 10 Dec 2026, 10:20 AM EST/)).toBeInTheDocument();
    await rig.user.click(dialog.getByRole("button", { name: "Carry on viewing" }));
    await findBanner();
    expect(starts(rig)).toBe(0);
    await waitFor(() => {
      expect(areaRequests(rig).length).toBeGreaterThan(0);
    });
    expect(areaRequests(rig).every((r) => r.session === mine)).toBe(true);
  });

  it("Carry_on_reads_the_list_again_and_carries_on_with_the_same_view", async () => {
    const rig = setup({ route: paths.dealer(tenantId), sessions: [liveSession(1)] });
    const dialog = await openDialog(rig);
    await rig.user.click(await dialog.findByRole("button", { name: "Carry on viewing" }));
    await findBanner();
    // Read on opening and again on the press.
    expect(listReads(rig)).toBe(2);
    expect(starts(rig)).toBe(0);
  });

  it("Carry_on_after_the_views_time_ran_out_asks_for_a_reason_and_enters_nothing", async () => {
    const rig = setup({ route: paths.dealer(tenantId), sessions: [liveSession(1)] });
    const dialog = await openDialog(rig);
    expect(await dialog.findByRole("button", { name: "Carry on viewing" })).toBeInTheDocument();
    // The view's thirty minutes run out while the form is open (the injected clock moves the fake server's clock too).
    await advance(rig.clock, 31 * 60_000);
    await rig.user.click(dialog.getByRole("button", { name: "Carry on viewing" }));
    expect(await dialog.findByText("Your earlier view has ended. Give a reason to start a new one.")).toBeInTheDocument();
    await waitFor(() => {
      expect(dialog.getByLabelText(/Reason/)).toHaveFocus();
    });
    expect(dialog.queryByRole("button", { name: "Carry on viewing" })).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Viewing as the dealer" })).not.toBeInTheDocument();
    expect(areaRequests(rig)).toEqual([]);
    expect(isRemembered(tenantId, mine)).toBe(false);
    expect(rig.app.location().startsWith(paths.dealerTexting(tenantId))).toBe(true);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Carry_on_after_the_view_was_ended_elsewhere_adopts_no_other_view", async () => {
    // Another of the staff member's own views, newer, appears meanwhile: it is not taken on by itself either.
    const rig = setup({ route: paths.dealer(tenantId), sessions: [liveSession(1)] });
    const dialog = await openDialog(rig);
    expect(await dialog.findByRole("button", { name: "Carry on viewing" })).toBeInTheDocument();
    rig.fake.endSession(mine);
    await rig.user.click(dialog.getByRole("button", { name: "Carry on viewing" }));
    expect(await dialog.findByText("Your earlier view has ended. Give a reason to start a new one.")).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Viewing as the dealer" })).not.toBeInTheDocument();
    expect(areaRequests(rig)).toEqual([]);
  });

  it("Carry_on_is_one_read_while_it_checks_and_the_button_is_busy", async () => {
    const rig = setup({ route: paths.dealer(tenantId), sessions: [liveSession(1)] });
    const dialog = await openDialog(rig);
    const carry = await dialog.findByRole("button", { name: "Carry on viewing" });
    await tick();
    const held = rig.fake.hold("GET", `/ops/tenants/${tenantId}/impersonation`);
    await rig.user.click(carry);
    await held.arrived;
    expect(carry).toHaveAttribute("aria-disabled", "true");
    await rig.user.click(carry);
    held.release();
    await findBanner();
    expect(listReads(rig)).toBe(2);
  });

  it("End_it_ends_my_open_session_and_asks_for_a_reason", async () => {
    const rig = setup({ route: paths.dealer(tenantId), sessions: [liveSession(1)] });
    const dialog = await openDialog(rig);
    await rig.user.click(await dialog.findByRole("button", { name: "End it" }));
    expect(await dialog.findByText("Your open view was ended. Give a reason to start a new one.")).toBeInTheDocument();
    await waitFor(() => {
      expect(dialog.getByLabelText(/Reason/)).toHaveFocus();
    });
    expect(rig.fake.sessions()[0]?.endedAt).not.toBeNull();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Other_staffs_open_view_is_one_neutral_line", async () => {
    const rig = setup({ route: paths.dealer(tenantId), sessions: [liveSession(2, fakeServerNow, { mine: false })] });
    const dialog = await openDialog(rig);
    expect(await dialog.findByText("Another staff member is also viewing as this dealer.")).toBeInTheDocument();
    expect(dialog.getByLabelText(/Reason/)).toBeInTheDocument();
    expect(dialog.queryByRole("button", { name: "Carry on viewing" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_lost_start_offers_the_session_it_may_have_started", async () => {
    const rig = setup({ route: paths.dealer(tenantId) });
    const dialog = await openDialog(rig);
    await rig.user.type(await dialog.findByLabelText(/Reason/), "Help");
    rig.fake.loseNextStartResponse();
    await rig.user.click(dialog.getByRole("button", { name: "Start viewing" }));
    expect(await dialog.findByText(/Your start may have gone through/)).toBeInTheDocument();
    expect(dialog.getByRole("button", { name: "Carry on viewing" })).toBeInTheDocument();
    // Read once on opening, once after the lost answer; sent once; never taken on by itself.
    expect(listReads(rig)).toBe(2);
    expect(starts(rig)).toBe(1);
    expect(rig.app.location().startsWith(paths.dealerTexting(tenantId))).toBe(true);
  });

  it("A_lost_start_with_an_unreadable_list_checks_first_next_time", async () => {
    const rig = setup({ route: paths.dealer(tenantId) });
    const dialog = await openDialog(rig);
    await rig.user.type(await dialog.findByLabelText(/Reason/), "Help");
    server.use(http.post(`/ops/tenants/${tenantId}/impersonation`, () => HttpResponse.error(), { once: true }));
    server.use(http.get(`/ops/tenants/${tenantId}/impersonation`, () => problemResponse(503, "unavailable", "Unavailable."), { once: true }));
    // The query client retries a 5xx read twice: all three fail here.
    server.use(http.get(`/ops/tenants/${tenantId}/impersonation`, () => problemResponse(503, "unavailable", "Unavailable."), { once: true }));
    server.use(http.get(`/ops/tenants/${tenantId}/impersonation`, () => problemResponse(503, "unavailable", "Unavailable."), { once: true }));
    await rig.user.click(dialog.getByRole("button", { name: "Start viewing" }));
    expect(await dialog.findByText("We could not confirm whether viewing started.")).toBeInTheDocument();
    const before = listReads(rig);
    await rig.user.click(dialog.getByRole("button", { name: "Start viewing" }));
    await findBanner();
    // The list was read again before the second start was sent.
    expect(listReads(rig)).toBeGreaterThan(before);
    const order = rig.sent.filter((r) => r.path.endsWith("/impersonation")).map((r) => r.method);
    expect(order.lastIndexOf("GET")).toBeLessThan(order.lastIndexOf("POST"));
  });

  it("No_session_shows_the_start_form_in_place_inside_the_staff_console", async () => {
    const rig = setup({ route: settingsAt });
    expect(await screen.findByRole("heading", { level: 1, name: `View ${name} as dealer admin` })).toBeInTheDocument();
    expect(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Dealers" })).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Viewing as the dealer" })).not.toBeInTheDocument();
    expect(areaRequests(rig)).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();
    await rig.user.type(screen.getByLabelText(/Reason/), "Help");
    await rig.user.click(screen.getByRole("button", { name: "Start viewing" }));
    await findBanner();
    // The area opens where the address pointed.
    expect(await screen.findByRole("heading", { level: 1, name: "Messaging settings" })).toBeInTheDocument();
    expect(rig.app.location()).toBe(settingsAt);
  });

  it("Cancel_in_place_goes_to_the_dealers_page", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview });
    await rig.user.click(await screen.findByRole("button", { name: "Cancel" }));
    await waitFor(() => {
      expect(rig.app.location().startsWith(paths.dealerTexting(tenantId))).toBe(true);
    });
  });
});

describe("the banner", () => {
  it("Banner_is_on_every_page_of_the_view", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)], status: "Suspended" });
    await findBanner();
    for (const label of ["Overview", "People", "Onboarding progress", "Messaging providers", "Messaging settings", "Contract and limits", "Usage", "History"]) {
      await rig.user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: label }));
      expect(await screen.findByRole("heading", { level: 1, name: label })).toBeInTheDocument();
      expect(banner()).toHaveTextContent(`You are viewing as ${name}' administrator.`);
      expect(banner()).toHaveTextContent("This dealer is Suspended. Settings can still be changed.");
      expect(banner()).toHaveTextContent("20 minutes left, until 10 Dec 2026, 10:20 AM EST.");
      await waitFor(() => {
        expect(document.title).toBe(`Viewing as ${name} · ${label} · DealerDynamo`);
      });
    }
    // The area's eight pages and no chat entry: staff never see chat while viewing as the dealer.
    expect(within(screen.getByRole("navigation", { name: "Main menu" })).getAllByRole("listitem")).toHaveLength(8);
    expect(within(screen.getByRole("navigation", { name: "Main menu" })).queryByRole("link", { name: /Chat/ })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("The_time_left_counts_down_each_minute_and_warns_once", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await findBanner();
    await advance(rig.clock, 60_000);
    expect(banner()).toHaveTextContent("19 minutes left");
    expect(announcer()).toHaveTextContent("");
    expect(screen.queryByRole("button", { name: "Stay 30 more minutes" })).not.toBeInTheDocument();
    await advance(rig.clock, 14 * 60_000);
    expect(banner()).toHaveTextContent("5 minutes left");
    expect(announcer()).toHaveTextContent("5 minutes left. Choose Stay 30 more minutes to carry on viewing.");
    expect(screen.getByRole("button", { name: "Stay 30 more minutes" })).toBeInTheDocument();
    await advance(rig.clock, 4 * 60_000 + 30_000);
    expect(banner()).toHaveTextContent("Less than a minute left");
    // No request is made for the clock: only the overview page's own reads, once (its overview and the contract).
    expect(areaRequests(rig).map((r) => r.path).sort()).toEqual(["/api/admin/entitlements", "/api/admin/overview"]);
  });

  it("The_time_left_follows_the_servers_clock", async () => {
    // The server's clock is 10 minutes ahead: its session ends 20 minutes after its own now, 20 minutes from here too.
    setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1, new Date(fakeServerNow.getTime() + 10 * 60_000))], skew: 10 });
    expect(await findBanner()).toHaveTextContent("20 minutes left, until 10 Dec 2026, 10:20 AM EST.");
  });

  it("Stay_longer_renews_and_shows_the_new_end", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await findBanner();
    await advance(rig.clock, 16 * 60_000);
    await rig.user.click(screen.getByRole("button", { name: "Stay 30 more minutes" }));
    await waitFor(() => {
      expect(banner()).toHaveTextContent("30 minutes left, until 10 Dec 2026, 10:46 AM EST.");
    });
    expect(announcer()).toHaveTextContent("You can carry on viewing until 10 Dec 2026, 10:46 AM EST.");
    await waitFor(() => {
      expect(screen.getByText(/30 minutes left/)).toHaveFocus();
    });
    expect(screen.queryByRole("button", { name: "Stay 30 more minutes" })).not.toBeInTheDocument();
    expect(rig.fake.sessions()[0]?.expiresAt).toBe(minutes(46));
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("The_eight_hour_cap_is_explained", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1, fakeServerNow, { startedAt: minutes(-470), expiresAt: minutes(4) })] });
    await findBanner();
    expect(screen.queryByText(/A view lasts at most 8 hours/)).not.toBeInTheDocument();
    await rig.user.click(screen.getByRole("button", { name: "Stay 30 more minutes" }));
    expect(await screen.findByText("This view must end at 10 Dec 2026, 10:10 AM EST. A view lasts at most 8 hours.")).toBeInTheDocument();
    expect(banner()).toHaveTextContent("10 minutes left");
    await advance(rig.clock, 6 * 60_000);
    expect(screen.queryByRole("button", { name: "Stay 30 more minutes" })).not.toBeInTheDocument();
  });

  it("A_renew_refused_at_the_same_moment_reads_the_list", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await findBanner();
    await advance(rig.clock, 16 * 60_000);
    // Another tab renewed it meanwhile; this renew meets that change.
    rig.fake.setSessionExpiry(mine, minutes(40));
    rig.fake.raceNext("renew");
    await rig.user.click(screen.getByRole("button", { name: "Stay 30 more minutes" }));
    await waitFor(() => {
      expect(banner()).toHaveTextContent("24 minutes left, until 10 Dec 2026, 10:40 AM EST.");
    });
    expect(rig.app.location()).toBe(paths.viewAs(tenantId).overview);
  });
});

describe("ending a view", () => {
  it("Stop_ends_the_session_and_returns_to_the_dealer_page", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await nameShown();
    await rig.user.click(screen.getByRole("button", { name: "Stop and return to staff console" }));
    await waitFor(() => {
      expect(rig.app.location().startsWith(paths.dealerTexting(tenantId))).toBe(true);
    });
    expect(rig.fake.sessions()[0]?.endedAt).not.toBeNull();
    expect(toasts().getByText(`You stopped viewing as ${name}.`)).toBeInTheDocument();
    expect(isRemembered(tenantId, mine)).toBe(false);
    await waitFor(() => {
      expect(adminQueries(rig)).toEqual([]);
    });
    expect(screen.queryByText(/You left the view/)).not.toBeInTheDocument();
    // `gcTime: 0`: no run of the renew or end (whose variables are the session id) is kept once the banner has gone.
    await waitFor(() => {
      expect(rig.app.queryClient.getMutationCache().getAll().filter((m) => m.state.variables === mine)).toEqual([]);
    });
    // The person's own action: the dealer page's heading takes focus.
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1, name })).toHaveFocus();
    });
  });

  it("A_stop_that_fails_leaves_and_says_when_the_view_ends", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await nameShown();
    rig.fake.raceNext("end");
    await rig.user.click(screen.getByRole("button", { name: "Stop and return to staff console" }));
    await waitFor(() => {
      expect(rig.app.location().startsWith(paths.dealerTexting(tenantId))).toBe(true);
    });
    expect(
      toasts().getByText(
        `We could not confirm that viewing as ${name} ended. It ends by itself at 10 Dec 2026, 10:20 AM EST, or end it from View as dealer admin on the dealer's page.`,
      ),
    ).toBeInTheDocument();
    expect(isRemembered(tenantId, mine)).toBe(false);
  });


  it.each(Object.keys(notices) as (keyof typeof notices)[])("A_session_ended_elsewhere_stops_the_view_and_says_why: %s", async (code) => {
    const rig = setup({ route: settingsAt, sessions: [liveSession(1)] });
    await findBanner();
    await screen.findByRole("table", { name: "Texting" });
    await rig.user.click(within(senderRow()).getByRole("button", { name: /^Change/ }));
    await rig.user.type(within(panel()).getByLabelText(/New value/), "Typed by staff");
    if (code === "impersonation-expired") rig.shift.minutes = 21;
    if (code === "impersonation-ended") rig.fake.endSession(mine);
    if (code === "tenant-closed") {
      rig.fake.setStatus("Closed");
      rig.dealer.setTenant({ ...rig.dealer.current(), status: "Closed" });
    }
    if (code === "impersonation-invalid") rig.fake.setSessionMine(mine, false);
    await rig.user.click(within(panel()).getByRole("button", { name: "Save change" }));
    const notice = await screen.findByText(notices[code]);
    expect(rig.app.location()).toBe(paths.dealerTexting(tenantId));
    // The notice clears its router state once read, and stays on screen.
    await waitFor(() => {
      expect(rig.app.locationState()).toBeNull();
    });
    expect(screen.getByText(notices[code])).toBeInTheDocument();
    expect(screen.getByText("Anything you had not saved has not been saved.")).toBeInTheDocument();
    await waitFor(() => {
      expect(notice.closest("[tabindex='-1']")).toHaveFocus();
    });
    expect(rig.sent.filter((r) => r.method === "PUT")).toEqual([]);
    expect(rig.fake.settingRows()).toEqual([]);
    expect(isRemembered(tenantId, mine)).toBe(false);
    await waitFor(() => {
      expect(adminQueries(rig)).toEqual([]);
    });
    // Never a sign-out, never an error page; the notice's state is cleared once shown.
    expect(rig.app.locations.some((l) => l.startsWith(paths.signIn))).toBe(false);
    await waitFor(() => {
      expect(rig.app.locationState()).toBeNull();
    });
    expect(screen.queryByText(/You left the view/)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Expiry_by_the_clock_stops_the_view", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await findBanner();
    await tick();
    const before = areaRequests(rig).length;
    const reads = listReads(rig);
    await advance(rig.clock, 20 * 60_000);
    expect(await screen.findByText(notices["impersonation-expired"])).toBeInTheDocument();
    expect(rig.app.location().startsWith(paths.dealerTexting(tenantId))).toBe(true);
    // No area request for it; the list was read once.
    expect(areaRequests(rig).length).toBe(before);
    expect(listReads(rig)).toBe(reads + 1);
  });

  it("Expiry_by_the_clock_adopts_a_renewal_from_another_tab", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await findBanner();
    rig.fake.setSessionExpiry(mine, minutes(45));
    await advance(rig.clock, 20 * 60_000);
    await waitFor(() => {
      expect(banner()).toHaveTextContent("25 minutes left");
    });
    expect(rig.app.location()).toBe(paths.viewAs(tenantId).overview);
  });

  it("Expiry_by_the_clock_waits_for_a_save_already_sent", async () => {
    const rig = setup({ route: settingsAt, sessions: [liveSession(1, fakeServerNow, { expiresAt: minutes(1) })] });
    await findBanner();
    await screen.findByRole("table", { name: "Texting" });
    await rig.user.click(within(senderRow()).getByRole("button", { name: /^Change/ }));
    await rig.user.type(within(panel()).getByLabelText(/New value/), "Typed by staff");
    const held = rig.fake.hold("PUT", "/api/settings/sms.senderName");
    await rig.user.click(within(panel()).getByRole("button", { name: "Save change" }));
    await held.arrived;
    const reads = listReads(rig);
    rig.shift.minutes = -1; // the server still holds the session as live when the save arrives
    // After the save, the list no longer shows the session (the server's time has come).
    server.use(http.get(`/ops/tenants/${tenantId}/impersonation`, () => HttpResponse.json([]), { once: true }));
    await advance(rig.clock, 60_000, { settle: false });
    for (let i = 0; i < 20; i += 1) await act(() => Promise.resolve());
    // Waiting for the save's answer: nothing read, still in the view.
    expect(listReads(rig)).toBe(reads);
    expect(rig.app.location()).toBe(settingsAt);
    held.release();
    expect(await screen.findByText(notices["impersonation-expired"])).toBeInTheDocument();
    expect(rig.fake.settingRows()).toEqual([expect.objectContaining({ key: "sms.senderName", value: "Typed by staff" })]);
  });

  it("Leaving_by_navigation_keeps_the_session_and_says_so", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)], extra: [paths.dealer(tenantId)] });
    await findBanner();
    await rig.user.click(screen.getByRole("button", { name: `Test go to ${paths.dealer(tenantId)}` }));
    expect(
      await toasts().findByText(`You left the view of ${name}. It stays open for 20 more minutes: choose View as dealer admin on the dealer's page to carry on.`),
    ).toBeInTheDocument();
    expect(rig.fake.sessions()[0]?.endedAt).toBeNull();
    expect(isRemembered(tenantId, mine)).toBe(false);
    await waitFor(() => {
      expect(adminQueries(rig)).toEqual([]);
    });
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1, name })).toHaveFocus();
    });
    const dialog = await openDialog(rig);
    expect(await dialog.findByRole("button", { name: "Carry on viewing" })).toBeInTheDocument();
  });

  it("Sign_out_forgets_the_view", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await findBanner();
    expect(isRemembered(tenantId, mine)).toBe(true);
    await rig.user.click(screen.getByRole("button", { name: "Test sign out" }));
    await waitFor(() => {
      expect(rig.app.location()).toBe(paths.signIn);
    });
    expect(isRemembered(tenantId, mine)).toBe(false);
    expect(screen.queryByText(/You left the view/)).not.toBeInTheDocument();
    expect(adminQueries(rig)).toEqual([]);
    // Only Stop and End it end a session on the server.
    expect(rig.fake.sessions()[0]?.endedAt).toBeNull();
  });

  it("Sign_out_in_another_tab_forgets_the_view", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await findBanner();
    const other = new BroadcastChannel(sessionChannelName);
    act(() => {
      other.postMessage("ended");
    });
    await waitFor(() => {
      expect(rig.app.location()).toBe(paths.signIn);
    });
    expect(isRemembered(tenantId, mine)).toBe(false);
    expect(screen.queryByText(/You left the view/)).not.toBeInTheDocument();
    other.close();
  });
});

describe("isolation and requests", () => {
  it("StrictMode_double_mount_keeps_the_view_and_says_nothing", async () => {
    const clock = manualClock();
    const account = fakeAccountServer({ kind: "staff", session: "full" });
    const fake = fakeAdminServer({ tenantId, caller: "operator", name, sessions: [liveSession(1)], now: clock.now });
    server.use(...account.handlers, ...fake.handlers, ...fakeDealer(tenantDetail({ id: tenantId, name, status: "Active" })).handlers);
    renderWithProviders(
      <StrictMode>
        <AuthProvider>
          <AppRoutes table={table(clock)} />
        </AuthProvider>
      </StrictMode>,
      { route: paths.viewAs(tenantId).overview },
    );
    await findBanner();
    await act(async () => {
      await appSettled();
    });
    expect(isRemembered(tenantId, mine)).toBe(true);
    expect(screen.queryByText(/You left the view/)).not.toBeInTheDocument();
    expect(fake.requests.filter((r) => r.method !== "GET")).toEqual([]);
  });

  it("Reload_resumes_the_open_session", async () => {
    const first = setup({ route: settingsAt, sessions: [liveSession(1)] });
    await findBanner();
    expect(await screen.findByRole("heading", { level: 1, name: "Messaging settings" })).toBeInTheDocument();
    expect(listReads(first)).toBe(1);
    expect(starts(first)).toBe(0);
    expect(areaRequests(first).every((r) => r.session === mine)).toBe(true);
    // A reload: the page and its memory are gone; the server's session is not.
    first.app.unmount();
    forgetViewAsSessions();
    const second = setup({ route: settingsAt, sessions: [liveSession(1)] });
    await findBanner();
    expect(listReads(second)).toBe(1);
    expect(starts(second)).toBe(0);
    expect(areaRequests(second).every((r) => r.session === mine)).toBe(true);
  });

  it("Switching_dealer_never_shows_the_previous_dealers_data", async () => {
    const other = fakeAdminServer({ tenantId: otherId, caller: "operator", name: "Second Example Cars", sessions: [] });
    const otherDealer = fakeDealer(tenantDetail({ id: otherId, name: "Second Example Cars", status: "Active" }));
    server.use(...other.handlers, ...otherDealer.handlers);
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)], extra: [paths.viewAs(otherId).overview] });
    await findBanner();
    await waitFor(() => {
      expect(banner()).toHaveTextContent(name);
    });
    await rig.user.click(screen.getByRole("button", { name: `Test go to ${paths.viewAs(otherId).overview}` }));
    expect(await screen.findByRole("heading", { level: 1, name: "View Second Example Cars as dealer admin" })).toBeInTheDocument();
    // Nothing of A on the page; only the staff toast says that A's view was left (and stays open on the server).
    const page = document.body.cloneNode(true) as HTMLElement;
    for (const region of page.querySelectorAll("[aria-label='Notifications'], [aria-live]")) region.remove();
    expect(page.textContent).not.toContain(name);
    expect(toasts().getByText(new RegExp(`^You left the view of ${name}\\.`))).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Viewing as the dealer" })).not.toBeInTheDocument();
    await waitFor(() => {
      expect(adminQueries(rig)).toEqual([]);
    });
    expect(other.requests.filter((r) => r.path.startsWith("/api"))).toEqual([]);
  });

  it("Ops_requests_inside_the_view_carry_no_impersonation_headers", async () => {
    const rig = setup({ route: paths.dealer(tenantId) });
    const dialog = await openDialog(rig);
    await rig.user.type(await dialog.findByLabelText(/Reason/), "Help");
    await rig.user.click(dialog.getByRole("button", { name: "Start viewing" }));
    await findBanner();
    await advance(rig.clock, 26 * 60_000);
    await rig.user.click(screen.getByRole("button", { name: "Stay 30 more minutes" }));
    await waitFor(() => {
      expect(screen.queryByRole("button", { name: "Stay 30 more minutes" })).not.toBeInTheDocument();
    });
    await rig.user.click(screen.getByRole("button", { name: "Stop and return to staff console" }));
    await waitFor(() => {
      expect(rig.app.location().startsWith(paths.dealerTexting(tenantId))).toBe(true);
    });
    const ops = rig.sent.filter((r) => r.path.startsWith("/ops"));
    expect(ops.map((r) => `${r.method} ${r.path.replace(/[0-9a-f-]{36}/g, "{id}")}`)).toEqual(
      expect.arrayContaining(["GET /ops/tenants/{id}/impersonation", "POST /ops/tenants/{id}/impersonation", "POST /ops/tenants/{id}/impersonation/{id}/renew", "DELETE /ops/tenants/{id}/impersonation/{id}"]),
    );
    expect(ops.every((r) => r.tenant === null && r.session === null)).toBe(true);
    const area = areaRequests(rig);
    expect(area.length).toBeGreaterThan(0);
    expect(area.every((r) => r.tenant === tenantId && r.session !== null)).toBe(true);
  });

  it("Keys_page_in_the_view_has_no_key_entry", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).providers, sessions: [liveSession(1)] });
    await findBanner();
    expect((await screen.findAllByText(/keys can't be entered or replaced here/)).length).toBeGreaterThan(0);
    expect(document.querySelectorAll("input[type='password']")).toHaveLength(0);
    expect(rig.sent.filter((r) => r.path.endsWith("/secret"))).toEqual([]);
  });

  it("People_page_in_the_view_lists_people_read_only_and_writes_nothing", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).people, sessions: [liveSession(1)] });
    await findBanner();
    expect(await screen.findByRole("heading", { level: 2, name: "Active (1)" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Dana Example" })).toHaveAttribute("href", paths.viewAs(tenantId).person(fakePersonId(1)));
    // No invite control and no "You": the staff member is nobody on the dealer's list.
    expect(screen.queryByRole("link", { name: /Invite/ })).not.toBeInTheDocument();
    expect(screen.queryByText("You")).not.toBeInTheDocument();
    await appSettled();
    const people = rig.sent.filter((r) => r.path.startsWith("/api/admin/people"));
    expect(people.map((r) => `${r.method} ${r.path}`)).toEqual(["GET /api/admin/people"]);
    expect(people.every((r) => r.tenant === tenantId && r.session === fakeSessionId(1))).toBe(true);
    expect(rig.sent.filter((r) => r.path.startsWith("/api/") && r.method !== "GET")).toEqual([]);
  });

  it("The_session_id_is_never_in_storage_the_url_or_the_console", async () => {
    const setItem = vi.spyOn(Storage.prototype, "setItem");
    const cookie = vi.spyOn(Document.prototype, "cookie", "set");
    const logs = (["log", "info", "warn", "error", "debug"] as const).map((level) => vi.spyOn(console, level));
    const rig = setup({ route: paths.dealer(tenantId), extra: [paths.viewAs(tenantId).settings, paths.dealer(tenantId)] });
    // Every DOM snapshot, attributes included (live regions, toasts, data attributes, links).
    const snapshots: string[] = [];
    const observer = new MutationObserver(() => {
      snapshots.push(document.body.innerHTML);
    });
    observer.observe(document.body, { subtree: true, childList: true, characterData: true, attributes: true });
    const goTo = (to: string) => rig.user.click(screen.getByRole("button", { name: `Test go to ${to}` }));
    // Start.
    const dialog = await openDialog(rig);
    await rig.user.type(await dialog.findByLabelText(/Reason/), "Help");
    await rig.user.click(dialog.getByRole("button", { name: "Start viewing" }));
    await nameShown();
    const id = rig.fake.sessions()[0]?.sessionId ?? "";
    expect(id).not.toBe("");
    // Renew.
    await advance(rig.clock, 26 * 60_000);
    await rig.user.click(screen.getByRole("button", { name: "Stay 30 more minutes" }));
    await waitFor(() => {
      expect(announcer()).toHaveTextContent(/You can carry on viewing/);
    });
    // Leave by navigation, then come back: nothing in memory, so the list resumes it.
    await goTo(paths.dealer(tenantId));
    await toasts().findByText(/You left the view/);
    const reads = listReads(rig);
    await goTo(paths.viewAs(tenantId).settings);
    await nameShown();
    expect(listReads(rig)).toBe(reads + 1);
    // An error path: a stop that is not confirmed (its toast), the session still open on the server.
    rig.fake.raceNext("end");
    await rig.user.click(screen.getByRole("button", { name: "Stop and return to staff console" }));
    await toasts().findByText(/We could not confirm that viewing/);
    // Back again (resumed through the list), then a forced stop.
    await goTo(paths.viewAs(tenantId).settings);
    await nameShown();
    rig.fake.endSession(id);
    await rig.user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "History" }));
    expect(await screen.findByText(notices["impersonation-ended"])).toBeInTheDocument();
    observer.disconnect();
    snapshots.push(document.body.innerHTML);
    expect(setItem.mock.calls.flat().join(" ")).not.toContain(id);
    expect(cookie.mock.calls.flat().join(" ")).not.toContain(id);
    for (const log of logs) expect(JSON.stringify(log.mock.calls)).not.toContain(id);
    expect(rig.app.locations.join(" ")).not.toContain(id);
    expect(JSON.stringify(rig.app.states)).not.toContain(id);
    expect(snapshots.some((html) => html.includes(id))).toBe(false);
    expect(localStorage.length + sessionStorage.length).toBe(0);
  });
});

describe("late answers (fix round 1)", () => {
  it("A_renew_answering_after_leaving_is_not_kept", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)], extra: [paths.dealer(tenantId)] });
    await nameShown();
    await advance(rig.clock, 16 * 60_000);
    const held = rig.fake.hold("POST", `/ops/tenants/${tenantId}/impersonation/${mine}/renew`);
    await rig.user.click(screen.getByRole("button", { name: "Stay 30 more minutes" }));
    await held.arrived;
    await rig.user.click(screen.getByRole("button", { name: `Test go to ${paths.dealer(tenantId)}` }));
    await toasts().findByText(/You left the view/);
    held.release();
    await tick();
    expect(isRemembered(tenantId, mine)).toBe(false);
    expect(rig.app.location()).toBe(paths.dealerTexting(tenantId));
  });

  it("A_renew_answering_after_a_forced_stop_is_not_kept", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await nameShown();
    await advance(rig.clock, 16 * 60_000);
    const held = rig.fake.hold("POST", `/ops/tenants/${tenantId}/impersonation/${mine}/renew`);
    await rig.user.click(screen.getByRole("button", { name: "Stay 30 more minutes" }));
    await held.arrived;
    // While the renew waits, an area read is refused with a session end reason: the view stops.
    server.use(
      http.get("/api/admin/history", () =>
        problemResponse(403, "forbidden", "The impersonation session is not valid.", { reasonCode: "impersonation-ended" }),
      ),
    );
    await rig.user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "History" }));
    expect(await screen.findByText(notices["impersonation-ended"])).toBeInTheDocument();
    // The renew then succeeds on the server: its answer must not bring the session back into memory.
    held.release();
    await tick();
    expect(rig.fake.sessions()[0]?.expiresAt).toBe(minutes(46));
    expect(isRemembered(tenantId, mine)).toBe(false);
    expect(rig.app.location()).toBe(paths.dealerTexting(tenantId));
  });

  it("A_start_answering_after_leaving_the_dealer_page_opens_nothing", async () => {
    const rig = setup({ route: paths.dealer(tenantId), extra: [paths.dealers] });
    server.use(...fakeTenantListHandler());
    const dialog = await openDialog(rig);
    await rig.user.type(await dialog.findByLabelText(/Reason/), "Help");
    const held = rig.fake.hold("POST", `/ops/tenants/${tenantId}/impersonation`);
    await rig.user.click(dialog.getByRole("button", { name: "Start viewing" }));
    await held.arrived;
    // The dialog is modal: leave as the browser's Back or an address would, past its focus trap.
    act(() => {
      // Outside the modal dialog the page is inert, so the button is found by its text rather than its role.
      const leave = [...document.querySelectorAll("button")].find((b) => b.textContent === `Test go to ${paths.dealers}`);
      if (leave !== undefined) fireEvent.click(leave);
    });
    await waitFor(() => {
      expect(rig.app.location()).toBe(paths.dealers);
    });
    held.release();
    await tick();
    expect(rig.app.location()).toBe(paths.dealers);
    const opened = rig.fake.sessions()[0]?.sessionId ?? "";
    expect(isRemembered(tenantId, opened)).toBe(false);
    // The session the server opened is offered the next time, never taken on by itself.
    await rig.user.click(await viewButton());
    expect(await screen.findByRole("button", { name: "Carry on viewing" })).toBeInTheDocument();
  });
});

describe("fix round 1", () => {
  it("A_browser_clock_more_than_an_hour_fast_still_views", async () => {
    // The server's clock is 61 minutes behind: beyond the bounded offset, so the view first thinks the time ran out.
    const serverNow = new Date(fakeServerNow.getTime() - 61 * 60_000);
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1, serverNow)], skew: -61 });
    await nameShown();
    await tick();
    expect(banner()).toHaveTextContent("20 minutes left");
    expect(rig.app.location()).toBe(paths.viewAs(tenantId).overview);
    await advance(rig.clock, 19 * 60_000);
    expect(banner()).toHaveTextContent("1 minute left");
  });

  it("Stop_then_leaving_quickly_says_nothing_about_the_view_staying_open", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)], extra: [paths.dealers] });
    server.use(...fakeTenantListHandler());
    await nameShown();
    const held = rig.fake.hold("DELETE", `/ops/tenants/${tenantId}/impersonation/${mine}`);
    await rig.user.click(screen.getByRole("button", { name: "Stop and return to staff console" }));
    await held.arrived;
    await rig.user.click(screen.getByRole("button", { name: `Test go to ${paths.dealers}` }));
    held.release();
    await tick();
    expect(screen.queryByText(/stays open/)).not.toBeInTheDocument();
    expect(rig.fake.sessions()[0]?.endedAt).not.toBeNull();
  });

  it("A_refusal_while_stop_is_on_its_way_completes_the_stop", async () => {
    const rig = setup({ route: settingsAt, sessions: [liveSession(1)] });
    await nameShown();
    await screen.findByRole("table", { name: "Texting" });
    await rig.user.click(within(senderRow()).getByRole("button", { name: /^Change/ }));
    await rig.user.type(within(panel()).getByLabelText(/New value/), "Typed by staff");
    const held = rig.fake.hold("DELETE", `/ops/tenants/${tenantId}/impersonation/${mine}`);
    await rig.user.click(screen.getByRole("button", { name: "Stop and return to staff console" }));
    await held.arrived;
    // The session is already ended in the fake's eyes? Not yet: end it as the Stop will, then a save is refused.
    rig.fake.endSession(mine);
    await rig.user.click(within(panel()).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(within(panel()).getByText("Viewing as the dealer has ended. Nothing was saved.")).toBeInTheDocument();
    });
    held.release();
    expect((await screen.findAllByText(`You stopped viewing as ${name}.`)).length).toBeGreaterThan(0);
    expect(screen.queryByText(notices["impersonation-ended"])).not.toBeInTheDocument();
  });

  it("A_start_refused_because_the_dealer_was_closed_says_so", async () => {
    const rig = setup({ route: paths.dealer(tenantId) });
    const dialog = await openDialog(rig);
    await rig.user.type(await dialog.findByLabelText(/Reason/), "Help");
    rig.fake.setStatus("Closed");
    await rig.user.click(dialog.getByRole("button", { name: "Start viewing" }));
    expect(await dialog.findByText(`${name} is Closed, so no one can view it as the dealer.`)).toBeInTheDocument();
    expect(dialog.queryByRole("button", { name: "Start viewing" })).not.toBeInTheDocument();
    expect(rig.fake.sessions()).toEqual([]);
  });

  it("A_start_refused_for_its_reason_marks_the_field", async () => {
    const rig = setup({ route: paths.dealer(tenantId) });
    const dialog = await openDialog(rig);
    await rig.user.type(await dialog.findByLabelText(/Reason/), "Help");
    server.use(
      http.post(`/ops/tenants/${tenantId}/impersonation`, () =>
        problemResponse(400, "validation-failed", "The request is not valid.", { errors: { reason: ["Required, 1 to 500 characters."] } }),
      ),
    );
    await rig.user.click(dialog.getByRole("button", { name: "Start viewing" }));
    expect(await dialog.findByText("Enter a reason of 1 to 500 characters.")).toBeInTheDocument();
    await waitFor(() => {
      expect(dialog.getByLabelText(/Reason/)).toHaveFocus();
    });
  });

  it.each([
    ["no answer", () => HttpResponse.error()],
    ["a server error", () => problemResponse(503, "unavailable", "Unavailable.")],
  ])("A_renew_that_fails_with_%s_says_so_and_keeps_the_view", async (_, answer) => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await nameShown();
    await advance(rig.clock, 16 * 60_000);
    server.use(http.post(`/ops/tenants/${tenantId}/impersonation/${mine}/renew`, answer));
    await rig.user.click(screen.getByRole("button", { name: "Stay 30 more minutes" }));
    expect(await within(banner()).findAllByText("We could not extend the view. Try again.")).toHaveLength(2);
    expect(announcer()).toHaveTextContent("We could not extend the view. Try again.");
    expect(rig.app.location()).toBe(paths.viewAs(tenantId).overview);
  });

  it.each([
    ["403 (not the starter)", "impersonation-invalid", (rig: Rig) => { rig.fake.setSessionMine(mine, false); }],
    [
      "404",
      "impersonation-invalid",
      () => { server.use(http.post(`/ops/tenants/${tenantId}/impersonation/${mine}/renew`, () => problemResponse(404, "not-found", "Not found."))); },
    ],
    ["tenant-closed", "tenant-closed", (rig: Rig) => { rig.fake.setStatus("Closed"); }],
  ] as const)("A_renew_refused_with_%s_stops_the_view", async (_, code, arrange) => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await nameShown();
    await advance(rig.clock, 16 * 60_000);
    arrange(rig);
    await rig.user.click(screen.getByRole("button", { name: "Stay 30 more minutes" }));
    expect(await screen.findByText(notices[code])).toBeInTheDocument();
    expect(isRemembered(tenantId, mine)).toBe(false);
  });

  it.each(["focus", "visibilitychange"] as const)("The_time_left_is_worked_out_again_on_%s", async (event) => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await nameShown();
    await tick();
    // The computer slept: the time moved, no timer ran.
    rig.clock.jump(7 * 60_000);
    expect(banner()).toHaveTextContent("20 minutes left");
    act(() => {
      if (event === "focus") window.dispatchEvent(new Event("focus"));
      else document.dispatchEvent(new Event("visibilitychange"));
    });
    expect(banner()).toHaveTextContent("13 minutes left");
  });

  it("The_warning_is_announced_once", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await nameShown();
    const said: string[] = [];
    const observer = new MutationObserver(() => {
      said.push(announcer().textContent);
    });
    observer.observe(announcer(), { subtree: true, childList: true, characterData: true });
    await advance(rig.clock, 15 * 60_000);
    await advance(rig.clock, 60_000);
    await advance(rig.clock, 60_000);
    observer.disconnect();
    expect(said.filter((text) => text !== "")).toEqual(["5 minutes left. Choose Stay 30 more minutes to carry on viewing."]);
  });
});

describe("People addresses under the view (final review C5)", () => {
  const dana = fakePersonId(1);
  const base = `/view-as/${tenantId}/people`;
  const addresses = [
    `${base}/invite`,
    `${base}/invite/`,
    `${base}/invite`.toUpperCase(),
    `${base}/${dana}`,
    `${base}/${dana}/`,
    `${base}/${dana}`.toUpperCase(),
  ];

  it.each(addresses)("%s on the app's own route table sends no write and shows no button or form control in main", async (address) => {
    server.use(
      ...fakeAccountServer({ kind: "staff", session: "full" }).handlers,
      ...fakeAdminServer({ tenantId, caller: "operator", name, sessions: [liveSession(1)], rooftops: [north] }).handlers,
      ...fakeDealer(tenantDetail({ id: tenantId, name, status: "Active" })).handlers,
      ...anyDealerOnboarding(),
    );
    const sent: string[] = [];
    const listener = ({ request }: { request: Request }) => {
      sent.push(`${request.method} ${new URL(request.url).pathname}`);
    };
    server.events.on("request:start", listener);
    recorders.push(() => {
      server.events.removeListener("request:start", listener);
    });
    const app = renderApp(address);
    appLocation = () => app.location();
    expect(await screen.findByRole("region", { name: "Viewing as the dealer" })).toBeInTheDocument();
    // The page has settled into whatever it shows for this address (a person, read-only, or the area's not-found page).
    expect(await screen.findByRole("heading", { level: 1 })).toBeInTheDocument();
    await act(async () => {
      await appSettled();
    });
    const main = screen.getByRole("main");
    expect(within(main).queryAllByRole("button").filter((b) => !b.closest('[aria-label="Viewing as the dealer"]'))).toEqual([]);
    expect(main.querySelectorAll("input, select, textarea, form")).toHaveLength(0);
    expect(sent.filter((r) => !r.startsWith("GET "))).toEqual([]);
  });
});
