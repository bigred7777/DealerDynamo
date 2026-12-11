import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { StrictMode } from "react";
import { useNavigate } from "react-router";
import { AppRoutes } from "../../app/App";
import { AuthProvider } from "../../app/AuthProvider";
import { renderWithProviders } from "../../test/render";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { sessionChannelName } from "../../app/AuthProvider";
import { paths, routePatterns } from "../../app/paths";
import { RequireStaff } from "../../app/RequireStaff";
import { routes } from "../../app/routes";
import { useAuth } from "../../app/useAuth";
import { fakeAccountServer } from "../../test/fakeAccount";
import { adminConnection, fakeAdminServer, fakeSessionId, liveSession, type AdminEntitlement, type SessionFixture } from "../../test/fixtures/admin";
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
import { isRemembered } from "./sessionStore";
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
  return { clock, shift, fake, dealer, app, user: userEvent.setup(), sent };
}

const banner = () => screen.getByRole("region", { name: "Viewing as the dealer" });
const findBanner = () => screen.findByRole("region", { name: "Viewing as the dealer" });
const toasts = () => within(screen.getByRole("region", { name: "Notifications" }));
const announcer = () => screen.getByTestId("view-as-announcer");
const viewButton = () => screen.findByRole("button", { name: `View ${name} as dealer admin` });
const listReads = (rig: Rig) => rig.sent.filter((r) => r.method === "GET" && r.path.endsWith("/impersonation")).length;
const starts = (rig: Rig) => rig.sent.filter((r) => r.method === "POST" && r.path.endsWith("/impersonation")).length;
const areaRequests = (rig: Rig) => rig.sent.filter((r) => r.path.startsWith("/api/admin") || r.path.startsWith("/api/settings"));
const adminQueries = (rig: Rig) => rig.app.queryClient.getQueryCache().findAll({ queryKey: ["admin"] });
const advance = async (clock: ManualClock, ms: number) => {
  await act(async () => {
    clock.advance(ms);
    await Promise.resolve();
  });
};
const tick = async (rig: Rig) => {
  await act(async () => {
    await appSettled();
  });
  expect(rig.app.location()).toBeDefined();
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
  return within(await screen.findByRole("dialog", { name: `View ${name} as the dealer` }));
}

describe("starting a view", () => {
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
    expect(await screen.findByRole("button", { name: `View ${name} as dealer admin` })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "View Closed Example Cars as dealer admin" })).not.toBeInTheDocument();
    // The dealer page of a Closed dealer: no entry, and a line saying why.
    await rig.user.click(screen.getByRole("button", { name: `Test go to ${paths.dealer(tenantId)}` }));
    expect(await screen.findByText(/no one can view it as the dealer/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /as dealer admin$/ })).not.toBeInTheDocument();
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
    expect(await screen.findByRole("heading", { level: 1, name: `View ${name} as the dealer` })).toBeInTheDocument();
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
    for (const label of ["Overview", "Onboarding progress", "Messaging providers", "Messaging settings", "Contract and limits", "Usage", "History"]) {
      await rig.user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: label }));
      expect(await screen.findByRole("heading", { level: 1, name: label })).toBeInTheDocument();
      expect(banner()).toHaveTextContent(`You are viewing as ${name}' administrator.`);
      expect(banner()).toHaveTextContent("This dealer is Suspended. Settings can still be changed.");
      expect(banner()).toHaveTextContent("20 minutes left, until 10 Dec 2026, 10:20 AM EST.");
      await waitFor(() => {
        expect(document.title).toBe(`Viewing as ${name} · ${label} · DealerDynamo`);
      });
    }
    expect(within(screen.getByRole("navigation", { name: "Main menu" })).getAllByRole("listitem")).toHaveLength(8);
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
    // No request is made for the clock.
    expect(areaRequests(rig).filter((r) => r.path !== "/api/admin/overview")).toEqual([]);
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
    await findBanner();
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
  });

  it("A_stop_that_fails_leaves_and_says_when_the_view_ends", async () => {
    const rig = setup({ route: paths.viewAs(tenantId).overview, sessions: [liveSession(1)] });
    await findBanner();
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
    expect(rig.app.location().startsWith(paths.dealerTexting(tenantId))).toBe(true);
    expect(screen.getByText("Anything you had not saved was not sent.")).toBeInTheDocument();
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
    await tick(rig);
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
    await advance(rig.clock, 60_000);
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
      await toasts().findByText(`You left the view of ${name}. It stays open for 20 minutes more: choose View as dealer admin on the dealer's page to carry on.`),
    ).toBeInTheDocument();
    expect(rig.fake.sessions()[0]?.endedAt).toBeNull();
    expect(isRemembered(tenantId, mine)).toBe(false);
    await waitFor(() => {
      expect(adminQueries(rig)).toEqual([]);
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
    const { forgetViewAsSessions } = await import("./sessionStore");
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
    expect(await screen.findByRole("heading", { level: 1, name: "View Second Example Cars as the dealer" })).toBeInTheDocument();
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

  it("The_session_id_is_never_in_storage_the_url_or_the_console", async () => {
    const setItem = vi.spyOn(Storage.prototype, "setItem");
    const cookie = vi.spyOn(Document.prototype, "cookie", "set");
    const logs = (["log", "info", "warn", "error", "debug"] as const).map((level) => vi.spyOn(console, level));
    const rig = setup({ route: paths.dealer(tenantId), extra: [paths.viewAs(tenantId).settings] });
    const seenText: string[] = [];
    const observer = new MutationObserver(() => {
      seenText.push(document.body.textContent);
    });
    observer.observe(document.body, { subtree: true, childList: true, characterData: true });
    // Start.
    const dialog = await openDialog(rig);
    await rig.user.type(await dialog.findByLabelText(/Reason/), "Help");
    await rig.user.click(dialog.getByRole("button", { name: "Start viewing" }));
    await findBanner();
    const id = rig.fake.sessions()[0]?.sessionId ?? "";
    expect(id).not.toBe("");
    // Renew.
    await advance(rig.clock, 26 * 60_000);
    await rig.user.click(screen.getByRole("button", { name: "Stay 30 more minutes" }));
    await waitFor(() => {
      expect(announcer()).toHaveTextContent(/You can carry on viewing/);
    });
    // Resume after leaving by navigation, through the list.
    await rig.user.click(screen.getByRole("button", { name: `Test go to ${paths.viewAs(tenantId).settings}` }));
    await rig.user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "History" }));
    // Stop.
    await rig.user.click(screen.getByRole("button", { name: "Stop and return to staff console" }));
    await waitFor(() => {
      expect(rig.app.location().startsWith(paths.dealerTexting(tenantId))).toBe(true);
    });
    // A forced stop on a new view.
    await rig.user.click(screen.getByRole("button", { name: `Test go to ${paths.viewAs(tenantId).settings}` }));
    await rig.user.type(await screen.findByLabelText(/Reason/), "Again");
    await rig.user.click(screen.getByRole("button", { name: "Start viewing" }));
    await findBanner();
    const second = rig.fake.sessions()[1]?.sessionId ?? "";
    rig.fake.endSession(second);
    await rig.user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "History" }));
    expect(await screen.findByText(notices["impersonation-ended"])).toBeInTheDocument();
    observer.disconnect();
    for (const secret of [id, second]) {
      expect(setItem.mock.calls.flat().join(" ")).not.toContain(secret);
      expect(cookie.mock.calls.flat().join(" ")).not.toContain(secret);
      for (const log of logs) expect(JSON.stringify(log.mock.calls)).not.toContain(secret);
      expect(rig.app.locations.join(" ")).not.toContain(secret);
      expect(JSON.stringify(rig.app.states)).not.toContain(secret);
      expect(seenText.some((text) => text.includes(secret))).toBe(false);
    }
    expect(localStorage.length + sessionStorage.length).toBe(0);
  });
});
