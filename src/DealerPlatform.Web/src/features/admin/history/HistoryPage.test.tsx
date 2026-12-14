import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, type HttpHandler } from "msw";
import { useState } from "react";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { paths } from "../../../app/paths";
import { RequireDealerAdmin } from "../../../app/RequireStaff";
import { routes } from "../../../app/routes";
import { DealerTestArea, ViewAsTestArea } from "../../../test/adminArea";
import { fakeAccountServer, fakeMe } from "../../../test/fakeAccount";
import { fakeAdminServer, fakeSessionId, historyRow, liveSession, staffActor, type AdminHistory, type FakeAdminOptions } from "../../../test/fixtures/admin";
import { fakeRooftopId, fakeServerNow } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { renderWithProviders } from "../../../test/render";
import { renderApp } from "../../../test/renderApp";
import { withRouteElement } from "../../../test/routeTable";
import { server } from "../../../test/server";
import { AdminShell } from "../area/AdminShell";
import { DealerAdminProvider } from "../area/DealerAdminProvider";
import { HistoryPage } from "./HistoryPage";

const tenantId = fakeMe.tenantId;
const north = { rooftopId: fakeRooftopId(1), name: "Example North Store" };
const south = { rooftopId: fakeRooftopId(2), name: "Example South Store" };
const minutesAgo = (n: number) => new Date(fakeServerNow.getTime() - n * 60_000).toISOString();
/** `count` made-up rows, newest first, one minute apart, each naming its position so a row can be found. */
const manyRows = (count: number): AdminHistory[] =>
  Array.from({ length: count }, (_, i) => historyRow({ at: minutesAgo(i), actor: `Person ${String(i + 1)}` }));
const footnote = "Only what changed and who changed it is shown here, not the values of settings or keys. When a view by DealerDynamo staff runs out by itself, it has no entry.";

type Options = Omit<FakeAdminOptions, "tenantId">;

function renderPage(options: Options = {}, mode: "dealer" | "viewAs" = "dealer", harness = false, before: HttpHandler[] = []) {
  const fake = fakeAdminServer({
    tenantId,
    caller: mode === "dealer" ? "dealerAdmin" : "operator",
    rooftops: [north, south],
    ...(mode === "viewAs" ? { sessions: [liveSession(1)] } : {}),
    ...options,
  });
  server.use(...fake.handlers);
  server.use(...before);
  const page = harness ? <Harness /> : <HistoryPage />;
  const ui =
    mode === "dealer" ? (
      <DealerTestArea tenantId={tenantId}>{page}</DealerTestArea>
    ) : (
      <ViewAsTestArea tenantId={tenantId} sessionId={fakeSessionId(1)}>
        {page}
      </ViewAsTestArea>
    );
  return { fake, ...renderWithProviders(ui) };
}

function Harness() {
  const [shown, setShown] = useState(true);
  return (
    <>
      <button type="button" onClick={() => { setShown((s) => !s); }}>
        {shown ? "Leave the page" : "Open the page"}
      </button>
      {shown && <HistoryPage />}
    </>
  );
}

async function list(): Promise<HTMLElement> {
  const region = await screen.findByRole("region", { name: "Changes to your account" });
  return within(region).getByRole("list");
}

/** Each entry's sentence (the first line of the item), in order. */
async function sentences(): Promise<string[]> {
  return within(await list()).getAllByRole("listitem").map((item) => item.querySelector("p")?.textContent ?? "");
}

const historyReads = (fake: ReturnType<typeof fakeAdminServer>) => fake.requests.filter((r) => r.method === "GET" && r.path === "/api/admin/history");

describe("HistoryPage", () => {
  it("Each_kind_of_change_reads_as_a_sentence", async () => {
    renderPage({
      history: [
        historyRow({ at: minutesAgo(1), what: "StaffView", action: "Ops:ImpersonationEnd" }),
        historyRow({ at: minutesAgo(2), what: "StaffView", action: "Ops:ImpersonationStart" }),
        historyRow({ at: minutesAgo(3), what: "AccountStatus", action: "Ops:SetTenantStatus" }),
        historyRow({ at: minutesAgo(4), what: "Connection", action: "Update", rooftopId: north.rooftopId, actor: "Dana Example" }),
        historyRow({ at: minutesAgo(5), what: "Connection", action: "Insert", actor: staffActor }),
        historyRow({ at: minutesAgo(6), what: "ContractLimit", action: "Update", rooftopId: south.rooftopId, actor: staffActor }),
        historyRow({ at: minutesAgo(7), what: "ContractLimit", action: "Insert", actor: staffActor }),
        historyRow({ at: minutesAgo(8), action: "Delete", settingKey: "sms.senderName", rooftopId: south.rooftopId, actor: "Dana Example" }),
        historyRow({ at: minutesAgo(9), action: "Update", settingKey: "QuietHoursStart", rooftopId: north.rooftopId, actor: staffActor }),
        historyRow({ at: minutesAgo(10), action: "Insert", settingKey: "sms.senderName", rooftopId: null, actor: "Dana Example" }),
      ],
    });
    expect(await sentences()).toEqual([
      "DealerDynamo staff stopped viewing your administration area.",
      "DealerDynamo staff started viewing your administration area.",
      "DealerDynamo staff changed your account status.",
      "Dana Example updated a messaging connection for Example North Store.",
      "DealerDynamo staff set up a messaging connection for your whole group.",
      "DealerDynamo staff changed when a contract limit ends for Example South Store.",
      "DealerDynamo staff added a contract limit for your whole group.",
      'Dana Example cleared Example South Store\'s own value for the setting "Texting sender name".',
      'DealerDynamo staff changed the setting "Sending starts" for Example North Store.',
      'Dana Example set the setting "Texting sender name" for your whole group.',
    ]);
    // An ordered list under the page's h2; the shell owns the h1.
    expect((await list()).tagName).toBe("OL");
    expect(screen.getByRole("heading", { level: 2, name: "Changes to your account" })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { level: 1 })).not.toBeInTheDocument();
    expect(screen.getByText(footnote)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Staff_changes_are_attributed_to_DealerDynamo_staff", async () => {
    // The signed-in user's own name is shown as sent, never as "You"; staff only ever as "DealerDynamo staff".
    renderPage({
      history: [
        historyRow({ at: minutesAgo(1), actor: staffActor, settingKey: "TimeZone", rooftopId: north.rooftopId }),
        historyRow({ at: minutesAgo(2), actor: fakeMe.displayName, settingKey: "TimeZone", rooftopId: north.rooftopId }),
      ],
    });
    expect(await sentences()).toEqual([
      'DealerDynamo staff changed the setting "Time zone" for Example North Store.',
      `${fakeMe.displayName} changed the setting "Time zone" for Example North Store.`,
    ]);
    expect(screen.queryByText(/\bYou\b/)).not.toBeInTheDocument();
  });

  it("Unknown_kinds_are_shown_by_code", async () => {
    renderPage({
      history: [
        historyRow({ at: minutesAgo(1), what: "Widget" as AdminHistory["what"], action: "Insert" }),
        historyRow({ at: minutesAgo(2), action: "SoftDelete", settingKey: "QuietHoursEnd" }),
        historyRow({ at: minutesAgo(3), action: "Update", settingKey: "future.setting" }),
        historyRow({ at: minutesAgo(4), action: "Update", settingKey: null }),
        historyRow({ at: minutesAgo(5), what: "ContractLimit", action: "Insert", rooftopId: fakeRooftopId(7) }),
      ],
    });
    expect(await sentences()).toEqual([
      "Dana Example made a change (Widget, Insert).",
      'Dana Example made a change to the setting "Sending ends" for your whole group (SoftDelete).',
      'Dana Example changed the setting "future.setting" for your whole group.',
      "Dana Example changed a setting for your whole group.",
      "Dana Example added a contract limit for a store not on your list.",
    ]);
    // A store not on the list is never shown by its id.
    expect(document.body).not.toHaveTextContent(fakeRooftopId(7));
  });

  it("Show_more_reads_up_to_two_hundred", async () => {
    const user = userEvent.setup();
    const { fake } = renderPage({ history: manyRows(250) });
    expect(await sentences()).toHaveLength(50);
    expect(historyReads(fake).map((r) => r.query)).toEqual(["?take=50"]);
    const held = fake.hold("GET", "/api/admin/history");
    const more = screen.getByRole("button", { name: "Show more" });
    await user.click(more);
    await held.arrived;
    // The list stays on screen while the larger read runs; the button is busy and a second press sends nothing.
    expect(await sentences()).toHaveLength(50);
    expect(more).toHaveAttribute("aria-disabled", "true");
    await user.click(more);
    held.release();
    await waitFor(async () => { expect(await sentences()).toHaveLength(200); });
    expect(historyReads(fake).map((r) => r.query)).toEqual(["?take=50", "?take=200"]);
    // Focus moves to the first new entry (the person's own action); no button past 200, and a line says so.
    const items = within(await list()).getAllByRole("listitem");
    expect(items[50]).toHaveFocus();
    expect(items[50]).toHaveTextContent("Person 51 changed");
    expect(screen.queryByRole("button", { name: "Show more" })).not.toBeInTheDocument();
    expect(screen.getByText("Only the latest 200 changes are shown here.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Show_more_is_offered_only_when_there_may_be_more", async () => {
    renderPage({ history: manyRows(49) });
    expect(await sentences()).toHaveLength(49);
    expect(screen.queryByRole("button", { name: "Show more" })).not.toBeInTheDocument();
    expect(screen.queryByText("Only the latest 200 changes are shown here.")).not.toBeInTheDocument();
  });

  it("Show_more_disappears_when_everything_is_shown", async () => {
    const user = userEvent.setup();
    renderPage({ history: manyRows(60) });
    expect(await sentences()).toHaveLength(50);
    await user.click(screen.getByRole("button", { name: "Show more" }));
    await waitFor(async () => { expect(await sentences()).toHaveLength(60); });
    expect(within(await list()).getAllByRole("listitem")[50]).toHaveFocus();
    expect(screen.queryByRole("button", { name: "Show more" })).not.toBeInTheDocument();
    expect(screen.queryByText("Only the latest 200 changes are shown here.")).not.toBeInTheDocument();
  });

  it("Show_more_with_nothing_older_says_so_where_focus_lands", async () => {
    const user = userEvent.setup();
    renderPage({ history: manyRows(50) });
    expect(await sentences()).toHaveLength(50);
    await user.click(screen.getByRole("button", { name: "Show more" }));
    const status = await screen.findByText("There are no older changes.");
    expect(status).toHaveFocus();
    expect(screen.queryByRole("button", { name: "Show more" })).not.toBeInTheDocument();
    expect(await sentences()).toHaveLength(50);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Viewing_as_the_dealer_a_revisit_starts_again_at_fifty_and_show_more_uses_the_kept_answer", async () => {
    // Fix round 1, I1: the 200 answer stays cached for five minutes in view-as mode; a revisit must not show it until Show more is pressed.
    for (const count of [120, 250, 50]) {
      const user = userEvent.setup();
      const { fake, unmount } = renderPage({ history: manyRows(count) }, "viewAs", true);
      expect(await sentences()).toHaveLength(50);
      await user.click(screen.getByRole("button", { name: "Show more" }));
      await waitFor(async () => { expect(await sentences()).toHaveLength(Math.min(count, 200)); });
      await user.click(screen.getByRole("button", { name: "Leave the page" }));
      await user.click(screen.getByRole("button", { name: "Open the page" }));
      expect(await sentences()).toHaveLength(50);
      expect(screen.getByRole("button", { name: "Show more" })).toBeInTheDocument();
      expect(screen.queryByText("Only the latest 200 changes are shown here.")).not.toBeInTheDocument();
      expect(screen.queryByText("There are no older changes.")).not.toBeInTheDocument();
      // Pressed again within five minutes: the kept answer, no further (audited) read, and focus still moves.
      await user.click(screen.getByRole("button", { name: "Show more" }));
      if (count > 50) {
        await waitFor(async () => { expect(await sentences()).toHaveLength(Math.min(count, 200)); });
        expect(within(await list()).getAllByRole("listitem")[50]).toHaveFocus();
      } else {
        expect(await screen.findByText("There are no older changes.")).toHaveFocus();
      }
      expect(historyReads(fake).map((r) => r.query)).toEqual(["?take=50", "?take=200"]);
      unmount();
      server.resetHandlers();
    }
  });

  it("A_change_made_meanwhile_does_not_move_focus_to_an_entry_already_seen", async () => {
    // Fix round 1, M1: one new entry arrives between the 50 read and the 200 read.
    const user = userEvent.setup();
    const newest = historyRow({ at: fakeServerNow.toISOString(), actor: "Newest Person" });
    const { fake } = renderPage({ history: manyRows(60) });
    expect(await sentences()).toHaveLength(50);
    fake.setHistory([newest, ...manyRows(60)]);
    await user.click(screen.getByRole("button", { name: "Show more" }));
    await waitFor(async () => { expect(await sentences()).toHaveLength(61); });
    const items = within(await list()).getAllByRole("listitem");
    // Person 50 was the last entry shown; the first new one is Person 51, at position 52 now.
    expect(items[51]).toHaveTextContent("Person 51 changed");
    expect(items[51]).toHaveFocus();
    // Only the entry that takes focus can be focused by script; none is in the Tab order.
    expect(items.filter((item) => item.hasAttribute("tabindex"))).toEqual([items[51]]);
  });

  it("Entries_about_different_people_at_the_same_moment_are_told_apart", async () => {
    // Sixty deactivations in one moment by the same person differ only by who was deactivated: the entry last shown is found by that too.
    const user = userEvent.setup();
    const at = minutesAgo(5);
    const row = (n: number) =>
      historyRow({
        at,
        what: "Person",
        action: "People:Deactivated",
        settingKey: null,
        person: { personId: `00000000-0000-4000-8000-0000000f${String(n).padStart(4, "0")}`, personName: `Person ${String(n)}`, before: null, after: null, administrator: null },
      });
    const rows = Array.from({ length: 60 }, (_, i) => row(i + 1));
    const { fake } = renderPage({ history: rows });
    expect(await sentences()).toHaveLength(50);
    fake.setHistory([historyRow({ at: fakeServerNow.toISOString(), actor: "Newest Person" }), ...rows]);
    await user.click(screen.getByRole("button", { name: "Show more" }));
    await waitFor(async () => { expect(await sentences()).toHaveLength(61); });
    const items = within(await list()).getAllByRole("listitem");
    expect(items[51]).toHaveTextContent("Dana Example deactivated Person 51.");
    expect(items[51]).toHaveFocus();
  });

  it("People_changes_read_in_the_dealers_words", async () => {
    const person = (personName: string, more: Partial<NonNullable<AdminHistory["person"]>> = {}) => ({
      personId: "00000000-0000-4000-8000-0000000f0002",
      personName,
      before: null,
      after: null,
      administrator: null,
      ...more,
    });
    const entry = (n: number, action: string, more: Partial<NonNullable<AdminHistory["person"]>> = {}, actor = "Dana Example") =>
      historyRow({ at: minutesAgo(n), what: "Person", action, actor, settingKey: null, person: person("Sam Example", more) });
    renderPage({
      history: [
        entry(1, "People:Invited", { administrator: false, after: [{ rooftopId: north.rooftopId, roles: ["Salesperson", "BDC Agent"] }] }),
        entry(2, "People:InvitationSent"),
        entry(3, "Ops:ResendInvite", {}, staffActor),
        entry(4, "People:InvitationWithdrawn"),
        entry(5, "People:InvitedAgain"),
        entry(6, "People:NameChanged"),
        entry(7, "People:RolesChanged", {
          before: [{ rooftopId: north.rooftopId, roles: ["Salesperson"] }],
          after: [{ rooftopId: north.rooftopId, roles: ["Sales Manager"] }, { rooftopId: south.rooftopId, roles: ["Technician"] }],
        }),
        entry(8, "People:MadeAdministrator"),
        entry(9, "People:NoLongerAdministrator"),
        entry(10, "People:Deactivated"),
        entry(11, "People:Reactivated"),
        entry(12, "People:TwoFactorReset"),
        entry(13, "People:TwoFactorReset", {}, staffActor),
        entry(14, "People:MadeAdministrator", {}, staffActor),
        entry(15, "People:Invited", { administrator: true, after: [] }, staffActor),
      ],
    });
    expect(await sentences()).toEqual([
      "Dana Example invited Sam Example as Salesperson and BDC Agent at Example North Store.",
      "Dana Example sent Sam Example's invitation again.",
      "DealerDynamo staff sent Sam Example's invitation again.",
      "Dana Example withdrew Sam Example's invitation.",
      "Dana Example invited Sam Example again.",
      "Dana Example changed Sam Example's name.",
      "Dana Example changed Sam Example's roles: at Example North Store from Salesperson to Sales Manager; at Example South Store from no roles to Technician.",
      "Dana Example made Sam Example an administrator.",
      "Dana Example switched off Administrator for Sam Example.",
      "Dana Example deactivated Sam Example.",
      "Dana Example reactivated Sam Example.",
      "Dana Example reset Sam Example's two-factor.",
      "DealerDynamo staff reset Sam Example's two-factor.",
      "DealerDynamo staff made Sam Example an administrator.",
      "DealerDynamo staff invited Sam Example as an administrator.",
    ]);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_change_made_meanwhile_with_nothing_older_still_says_so", async () => {
    const user = userEvent.setup();
    const { fake } = renderPage({ history: manyRows(50) });
    expect(await sentences()).toHaveLength(50);
    fake.setHistory([historyRow({ at: fakeServerNow.toISOString(), actor: "Newest Person" }), ...manyRows(50)]);
    await user.click(screen.getByRole("button", { name: "Show more" }));
    expect(await screen.findByText("There are no older changes.")).toHaveFocus();
    expect(await sentences()).toHaveLength(51);
  });

  it("A_failed_show_more_keeps_the_list_and_can_be_tried_again", async () => {
    const user = userEvent.setup();
    let fail = true;
    /** Every take=200 request that reached the network, failed or passed on to the fake. */
    const larger: string[] = [];
    renderPage({ history: manyRows(80) }, "dealer", false, [
      http.get("/api/admin/history", ({ request }) => {
        if (new URL(request.url).searchParams.get("take") !== "200") return undefined;
        larger.push(fail ? "failed" : "answered");
        return fail ? problemResponse(503, "unavailable", "Service unavailable") : undefined;
      }),
    ]);
    expect(await sentences()).toHaveLength(50);
    const more = screen.getByRole("button", { name: "Show more" });
    await user.click(more);
    expect(await screen.findByText("Older changes could not be loaded. Try Show more again.")).toBeInTheDocument();
    // Announced as a failed Refresh is: in the page's live region.
    const live = screen.getByText("Older changes could not be loaded", { exact: true }).closest("[aria-live='polite']");
    expect(live).not.toBeNull();
    expect(await sentences()).toHaveLength(50);
    expect(more).toHaveFocus();
    fail = false;
    await user.click(more);
    await waitFor(async () => { expect(await sentences()).toHaveLength(80); });
    expect(screen.queryByText("Older changes could not be loaded. Try Show more again.")).not.toBeInTheDocument();
    expect(live?.textContent).toBe("");
    // Dealer mode, so the count follows the area's dealer policy: a 503 is retried twice (three requests), then the one that worked.
    expect(larger).toEqual(["failed", "failed", "failed", "answered"]);
  });

  it("Refresh_reads_only_the_list_on_screen_once_and_announces", async () => {
    const user = userEvent.setup();
    const { fake } = renderPage({ history: manyRows(70) });
    expect(await sentences()).toHaveLength(50);
    const held = fake.hold("GET", "/api/admin/history");
    const refresh = screen.getByRole("button", { name: "Refresh" });
    await user.click(refresh);
    await held.arrived;
    expect(refresh).toHaveAttribute("aria-disabled", "true");
    await user.click(refresh);
    // A new change arrives meanwhile.
    fake.setHistory([historyRow({ at: fakeServerNow.toISOString(), actor: "Newest Person" }), ...manyRows(70)]);
    held.release();
    expect(await screen.findByText("Refreshed")).toBeInTheDocument();
    expect((await sentences())[0]).toBe('Newest Person changed the setting "Sending starts" for your whole group.');
    expect(historyReads(fake).map((r) => r.query)).toEqual(["?take=50", "?take=50"]);
    expect(fake.requests.filter((r) => r.path === "/api/admin/overview")).toHaveLength(1);
    // After "Show more", Refresh re-reads the larger list only.
    await user.click(screen.getByRole("button", { name: "Show more" }));
    await waitFor(async () => { expect(await sentences()).toHaveLength(71); });
    await user.click(refresh);
    await waitFor(() => { expect(historyReads(fake).map((r) => r.query)).toEqual(["?take=50", "?take=50", "?take=200", "?take=200"]); });
    expect(await screen.findByText("Refreshed")).toBeInTheDocument();
    expect(await sentences()).toHaveLength(71);
  });

  it("A_failed_refresh_keeps_the_list_and_says_so", async () => {
    const user = userEvent.setup();
    let fail = false;
    renderPage({ history: manyRows(3) }, "dealer", false, [
      http.get("/api/admin/history", () => (fail ? problemResponse(503, "unavailable", "Service unavailable") : undefined)),
    ]);
    expect(await sentences()).toHaveLength(3);
    fail = true;
    await user.click(screen.getByRole("button", { name: "Refresh" }));
    expect(await screen.findByText("Your history could not be refreshed. What you see is from the last read.")).toBeInTheDocument();
    expect(screen.getByText("Your history could not be refreshed")).toBeInTheDocument();
    expect(await sentences()).toHaveLength(3);
  });

  it("One_read_per_visit_and_never_polled", async () => {
    const user = userEvent.setup();
    const { fake, queryClient } = renderPage({ history: manyRows(3) }, "dealer", true);
    expect(await sentences()).toHaveLength(3);
    expect(historyReads(fake)).toHaveLength(1);
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    await waitFor(() => {
      expect(queryClient.getQueryCache().findAll({ queryKey: ["admin"] }).filter((q) => JSON.stringify(q.queryKey).includes("history"))).toEqual([]);
    });
    await user.click(screen.getByRole("button", { name: "Open the page" }));
    expect(await sentences()).toHaveLength(3);
    await waitFor(() => { expect(historyReads(fake)).toHaveLength(2); });
    const query = queryClient.getQueryCache().findAll({ queryKey: ["admin"] }).find((q) => JSON.stringify(q.queryKey).includes("history"));
    expect((query?.options as { refetchInterval?: unknown } | undefined)?.refetchInterval).toBe(false);
  });

  it("Viewing_as_the_dealer_each_read_is_one_request_with_the_session", async () => {
    const user = userEvent.setup();
    const { fake } = renderPage({ history: manyRows(120) }, "viewAs", true);
    expect(await sentences()).toHaveLength(50);
    // A revisit within five minutes reads nothing (each read is audited).
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    await user.click(screen.getByRole("button", { name: "Open the page" }));
    expect(await sentences()).toHaveLength(50);
    expect(historyReads(fake)).toHaveLength(1);
    await user.click(screen.getByRole("button", { name: "Show more" }));
    await waitFor(async () => { expect(await sentences()).toHaveLength(120); });
    await user.click(screen.getByRole("button", { name: "Refresh" }));
    expect(await screen.findByText("Refreshed")).toBeInTheDocument();
    const reads = historyReads(fake);
    expect(reads.map((r) => r.query)).toEqual(["?take=50", "?take=200", "?take=200"]);
    expect(reads.every((r) => r.tenantHeader === tenantId && r.sessionHeader === fakeSessionId(1))).toBe(true);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Times_are_in_the_viewers_zone_with_the_zone_named", async () => {
    // The tests run in America/New_York: 15:00 UTC on 10 Dec 2026 is 10:00 AM EST.
    renderPage({ history: [historyRow({ at: "2026-12-10T15:00:00Z" })] });
    const item = within(await list()).getByRole("listitem");
    const time = item.querySelector("time");
    expect(time).toHaveAttribute("dateTime", "2026-12-10T15:00:00Z");
    expect(time).toHaveTextContent("10 Dec 2026, 10:00 AM EST");
  });

  it("No_history_says_so", async () => {
    renderPage({ history: [] });
    expect(await screen.findByText("Nothing has been recorded yet.")).toBeInTheDocument();
    expect(screen.queryByRole("list")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Show more" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_failed_read_says_so_with_Try_again", async () => {
    const user = userEvent.setup();
    let fail = true;
    renderPage({ history: manyRows(2) }, "dealer", false, [
      http.get("/api/admin/history", () => (fail ? problemResponse(503, "unavailable", "Service unavailable") : undefined)),
    ]);
    expect(await screen.findByRole("heading", { level: 2, name: "Your history could not be loaded" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    fail = false;
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await sentences()).toHaveLength(2);
  });

  it("The_page_waits_for_the_stores_and_says_so_when_they_cannot_be_read", async () => {
    renderPage({ history: manyRows(2) }, "dealer", false, [http.get("/api/admin/overview", () => problemResponse(503, "unavailable", "Service unavailable"))]);
    expect(await screen.findByRole("heading", { level: 2, name: "Your history could not be loaded" }, { timeout: 5000 })).toBeInTheDocument();
    expect(screen.queryByRole("list")).not.toBeInTheDocument();
  });

  it("Is_the_history_page_of_the_area", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", admin: true, session: "full" }).handlers);
    server.use(...fakeAdminServer({ tenantId, caller: "dealerAdmin", rooftops: [north], history: [historyRow()] }).handlers);
    const routeTable = withRouteElement(
      routes,
      paths.admin.overview,
      <RequireDealerAdmin>
        <DealerAdminProvider>
          <AdminShell today={new Date(2026, 11, 10, 9, 30)} />
        </DealerAdminProvider>
      </RequireDealerAdmin>,
    );
    renderApp(paths.admin.history, undefined, { routes: routeTable });
    expect(await screen.findByRole("heading", { level: 1, name: "History" })).toBeInTheDocument();
    expect(await sentences()).toEqual(['Dana Example changed the setting "Sending starts" for your whole group.']);
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
