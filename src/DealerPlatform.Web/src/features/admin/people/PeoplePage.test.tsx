import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse, type HttpHandler } from "msw";
import { useState } from "react";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { paths } from "../../../app/paths";
import { RequireDealerAdmin } from "../../../app/RequireStaff";
import { routes } from "../../../app/routes";
import { DealerTestArea, ViewAsTestArea } from "../../../test/adminArea";
import { fakeAccountServer, fakeMe } from "../../../test/fakeAccount";
import { fakeAdminServer, fakeSessionId, liveSession, type FakeAdminOptions } from "../../../test/fixtures/admin";
import {
  activePerson,
  deactivatedPerson,
  defaultAdministrator,
  fakePeople,
  fakePersonId,
  invitedPerson,
  withdrawnPerson,
  type PersonFixture,
} from "../../../test/fixtures/people";
import { problemResponse } from "../../../test/handlers";
import { renderWithProviders } from "../../../test/render";
import { renderApp } from "../../../test/renderApp";
import { withRouteElement } from "../../../test/routeTable";
import { server } from "../../../test/server";
import { AdminShell } from "../area/AdminShell";
import { DealerAdminProvider } from "../area/DealerAdminProvider";
import { useAdminArea } from "../area/AdminAreaContext";
import { adminKey } from "../area/adminKeys";
import { PeoplePage } from "./PeoplePage";
import { peopleListKey } from "./usePeople";

const tenantId = fakeMe.tenantId;
/** The page's clock: 13 Dec 2026, noon UTC. */
const now = () => new Date("2026-12-13T12:00:00Z");

const dana = defaultAdministrator;
const avery = activePerson(2, {
  displayName: "Avery Example",
  email: "avery.example@example.com",
});
const blake = activePerson(3, {
  displayName: "Blake Example",
  email: "blake.example@example.com",
});
const casey = invitedPerson(4, {
  displayName: "Casey Example",
  email: "casey.example@example.com",
  invitationExpiresAt: "2026-12-20T12:00:00Z",
});
const drew = invitedPerson(5, {
  displayName: "Drew Example",
  email: "drew.example@example.com",
  invitationExpiresAt: "2026-12-12T12:00:00Z",
});
const ellis = withdrawnPerson(6, {
  displayName: "Ellis Example",
  email: "ellis.example@example.com",
});
const finley = deactivatedPerson(7, {
  displayName: "Finley Example",
  email: "finley.example@example.com",
});
const everyone = [finley, blake, drew, dana, ellis, casey, avery];

type Options = Omit<FakeAdminOptions, "tenantId">;

function renderPage(
  people: PersonFixture[] = everyone,
  mode: "dealer" | "viewAs" = "dealer",
  options: Options = {},
  after: HttpHandler[] = [],
  harness = false,
) {
  const fake = fakeAdminServer({
    tenantId,
    caller: mode === "dealer" ? "dealerAdmin" : "operator",
    people: fakePeople({ people }),
    ...(mode === "viewAs" ? { sessions: [liveSession(1)] } : {}),
    ...options,
  });
  server.use(...fake.handlers);
  server.use(...after);
  const page = harness ? <Harness /> : <PeoplePage now={now} />;
  // Inside a <main>, as the shell renders every page.
  const ui =
    mode === "dealer" ? (
      <DealerTestArea tenantId={tenantId}>{page}</DealerTestArea>
    ) : (
      <ViewAsTestArea tenantId={tenantId} sessionId={fakeSessionId(1)}>
        {page}
      </ViewAsTestArea>
    );
  return { fake, ...renderWithProviders(<main>{ui}</main>) };
}

/** The page with a way to leave it and come back, and the list's key as `peopleListKey` gives it. */
function Harness() {
  const [shown, setShown] = useState(true);
  const area = useAdminArea();
  return (
    <>
      <button
        type="button"
        onClick={() => {
          setShown((s) => !s);
        }}
      >
        {shown ? "Leave the page" : "Open the page"}
      </button>
      <p>{`List key: ${JSON.stringify(peopleListKey(area))}`}</p>
      {shown && <PeoplePage now={now} />}
    </>
  );
}

/** The group headings, in order. */
async function groupHeadings(): Promise<string[]> {
  await screen.findAllByRole("heading", { level: 2 });
  return screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent);
}

/** The rows of a group's table (by its caption, "Active people"), each as its cells' text. */
function rowsOf(caption: string): string[][] {
  const table = within(screen.getByRole("region", { name: caption })).getByRole("table");
  return within(table)
    .getAllByRole("row")
    .slice(1)
    .map((row) => [...row.querySelectorAll("th, td")].map((cell) => cell.textContent));
}

function headersOf(caption: string): string[] {
  const table = within(screen.getByRole("region", { name: caption })).getByRole("table");
  return within(table)
    .getAllByRole("columnheader")
    .map((cell) => cell.textContent);
}

/** The dealer-mode area of these tests, for building keys. */
const dealerKeySource = { mode: "dealer", tenantId, sessionId: null } as const;

const peopleReads = (fake: ReturnType<typeof fakeAdminServer>) => fake.requests.filter((r) => r.path.startsWith("/api/admin/people"));

describe("PeoplePage", () => {
  it("Shows_three_groups_with_counts_each_sorted_by_name", async () => {
    renderPage();
    expect(await groupHeadings()).toEqual(["Active (3)", "Invited (2)", "Deactivated (2)"]);
    expect(rowsOf("Active people")).toEqual([
      ["Avery Example", "avery.example@example.com"],
      ["Blake Example", "blake.example@example.com"],
      ["Dana ExampleYouAdministrator", "dana.example@example.com"],
    ]);
    expect(rowsOf("Invited people")).toEqual([
      ["Casey Example", "casey.example@example.com", "Invitation expires 20 Dec 2026"],
      ["Drew Example", "drew.example@example.com", "Invitation expired"],
    ]);
    expect(rowsOf("Deactivated people")).toEqual([
      ["Ellis Example", "ellis.example@example.com", "Invitation withdrawn"],
      ["Finley Example", "finley.example@example.com", ""],
    ]);
    // The shell owns the h1; each group is a section named by its heading.
    expect(screen.queryByRole("heading", { level: 1 })).not.toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Invited (2)" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_Status_column_only_where_a_row_in_the_group_has_a_line", async () => {
    renderPage([dana, avery, casey, finley]);
    await groupHeadings();
    expect(headersOf("Active people")).toEqual(["Name", "Email address"]);
    expect(headersOf("Invited people")).toEqual(["Name", "Email address", "Status"]);
    expect(headersOf("Deactivated people")).toEqual(["Name", "Email address"]);
  });

  it("Empty_Invited_and_Deactivated_groups_are_hidden", async () => {
    renderPage([dana, avery]);
    expect(await groupHeadings()).toEqual(["Active (2)"]);
    expect(screen.queryByRole("region", { name: "Invited people" })).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Deactivated people" })).not.toBeInTheDocument();
  });

  it("An_empty_Active_group_is_hidden_like_the_others", async () => {
    renderPage([casey, ellis]);
    expect(await groupHeadings()).toEqual(["Invited (1)", "Deactivated (1)"]);
    expect(screen.queryByRole("region", { name: /^Active/ })).not.toBeInTheDocument();
    expect(screen.queryByText("No one is active.")).not.toBeInTheDocument();
  });

  it("People_with_the_same_name_have_links_that_say_the_address", async () => {
    const twin = invitedPerson(8, { displayName: "avery example ", email: "avery.second@example.com" });
    const blank = activePerson(9, { displayName: "", email: "nameless@example.com" });
    renderPage([dana, avery, twin, blank, blake]);
    await groupHeadings();
    expect(screen.getByRole("link", { name: "Avery Example (avery.example@example.com)" })).toHaveAttribute(
      "href",
      paths.admin.person(avery.id),
    );
    expect(screen.getByRole("link", { name: "avery example (avery.second@example.com)" })).toHaveAttribute(
      "href",
      paths.admin.person(twin.id),
    );
    // A name only one person has is said once; a blank name is shown (and sorted) as its address.
    expect(screen.getByRole("link", { name: "Blake Example" })).toBeInTheDocument();
    expect(rowsOf("Active people").map((r) => r[1])).toEqual([
      "avery.example@example.com",
      "blake.example@example.com",
      "dana.example@example.com",
      "nameless@example.com",
    ]);
    expect(screen.getByRole("link", { name: "nameless@example.com" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Marks_you_and_administrators", async () => {
    const admin = activePerson(8, {
      displayName: "Gray Example",
      isAdministrator: true,
      stores: [],
    });
    renderPage([dana, admin, avery]);
    await groupHeadings();
    const row = (name: string) => screen.getByRole("rowheader", { name: new RegExp(`^${name}`) });
    expect(within(row("Dana Example")).getByText("You")).toBeInTheDocument();
    expect(within(row("Dana Example")).getByText("Administrator")).toBeInTheDocument();
    expect(within(row("Gray Example")).queryByText("You")).not.toBeInTheDocument();
    expect(within(row("Gray Example")).getByText("Administrator")).toBeInTheDocument();
    expect(within(row("Avery Example")).queryByText("Administrator")).not.toBeInTheDocument();
    expect(screen.getAllByText("You")).toHaveLength(1);
  });

  it("The_invitation_line_follows_the_clock_and_withdrawn_wins", async () => {
    // Ends exactly now: expired. A withdrawn person with an expiry still reads as withdrawn.
    const atNow = invitedPerson(8, {
      displayName: "Gray Example",
      invitationExpiresAt: "2026-12-13T12:00:00Z",
    });
    const odd = withdrawnPerson(9, {
      displayName: "Harper Example",
      invitationExpiresAt: "2026-12-20T12:00:00Z",
    });
    renderPage([dana, atNow, odd]);
    await groupHeadings();
    expect(rowsOf("Invited people")[0]?.[2]).toBe("Invitation expired");
    expect(rowsOf("Deactivated people")[0]?.[2]).toBe("Invitation withdrawn");
  });

  it("Names_link_to_the_persons_page_and_Invite_a_person_to_the_invite_page", async () => {
    renderPage();
    await groupHeadings();
    expect(screen.getByRole("link", { name: "Avery Example" })).toHaveAttribute("href", paths.admin.person(avery.id));
    expect(screen.getByRole("link", { name: "Ellis Example" })).toHaveAttribute("href", paths.admin.person(ellis.id));
    expect(screen.getByRole("link", { name: "Invite a person" })).toHaveAttribute("href", paths.admin.invitePerson);
    // More than one person: no invitation to invite a colleague.
    expect(screen.queryByText(/You are the only person here/)).not.toBeInTheDocument();
  });

  it("Filters_by_name_or_address_and_counts_the_matches", async () => {
    const user = userEvent.setup();
    renderPage();
    await groupHeadings();
    const search = screen.getByRole("search", { name: "Find people" });
    const box = within(search).getByRole("searchbox", {
      name: "Find a person",
    });
    await user.type(box, "  EXAMPLE.COM ");
    expect(await groupHeadings()).toEqual(["Active (3)", "Invited (2)", "Deactivated (2)"]);
    expect(within(screen.getByRole("search", { name: "Find people" })).getByRole("status")).toHaveTextContent("7 people match");

    await user.clear(box);
    await user.type(box, "casey");
    expect(await groupHeadings()).toEqual(["Invited (1)"]);
    expect(rowsOf("Invited people").map((r) => r[0])).toEqual(["Casey Example"]);
    expect(within(screen.getByRole("search", { name: "Find people" })).getByRole("status")).toHaveTextContent("1 person matches");

    // By address only: "finley.example" is in no one's name but Finley's address.
    await user.clear(box);
    await user.type(box, "finley.example@");
    expect(await groupHeadings()).toEqual(["Deactivated (1)"]);

    await user.clear(box);
    await user.type(box, "ex");
    expect(within(screen.getByRole("search", { name: "Find people" })).getByRole("status")).toHaveTextContent("7 people match");
    await user.type(box, "ample nobody");
    expect(within(screen.getByRole("search", { name: "Find people" })).getByRole("status")).toHaveTextContent("No one matches");
    expect(screen.queryAllByRole("heading", { level: 2 }).map((h) => h.textContent)).toEqual(["No one matches"]);
    expect(screen.getByText("Try another name or address.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    await user.click(screen.getByRole("button", { name: "Clear" }));
    expect(box).toHaveValue("");
    expect(box).toHaveFocus();
    expect(await groupHeadings()).toEqual(["Active (3)", "Invited (2)", "Deactivated (2)"]);
    expect(within(screen.getByRole("search", { name: "Find people" })).getByRole("status")).toHaveTextContent("");
  });

  it("Filtering_reads_nothing_more", async () => {
    const user = userEvent.setup();
    const { fake } = renderPage();
    await groupHeadings();
    await user.type(screen.getByRole("searchbox", { name: "Find a person" }), "blake");
    expect(await groupHeadings()).toEqual(["Active (1)"]);
    expect(peopleReads(fake).map((r) => `${r.method} ${r.path}`)).toEqual(["GET /api/admin/people"]);
  });

  it("When_you_are_the_only_person_it_invites_a_colleague", async () => {
    renderPage([dana]);
    expect(await groupHeadings()).toEqual(["Active (1)"]);
    const line = screen.getByText(/You are the only person here\./);
    expect(line).toHaveTextContent("You are the only person here. Invite a colleague.");
    expect(within(line).getByRole("link", { name: "Invite a colleague" })).toHaveAttribute("href", paths.admin.invitePerson);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Loading_says_so", async () => {
    const fake = fakeAdminServer({ tenantId, caller: "dealerAdmin" });
    server.use(...fake.handlers);
    const held = fake.hold("GET", "/api/admin/people");
    renderWithProviders(
      <DealerTestArea tenantId={tenantId}>
        <PeoplePage now={now} />
      </DealerTestArea>,
    );
    await held.arrived;
    expect(screen.getByText("Loading people")).toBeInTheDocument();
    held.release();
    expect(await groupHeadings()).toEqual(["Active (1)"]);
    expect(screen.queryByText("Loading people")).not.toBeInTheDocument();
  });

  it("A_failed_read_says_so_with_Try_again", async () => {
    const user = userEvent.setup();
    let failures = 3;
    const failing = http.get("/api/admin/people", () => {
      if (failures === 0) return undefined;
      failures -= 1;
      return problemResponse(503, "unavailable", "The service is unavailable.");
    });
    const { fake } = renderPage([dana, avery], "dealer", {}, [failing]);
    // Dealer mode follows the area's policy: a 503 is tried three times, then the page says so.
    expect(
      await screen.findByRole("heading", {
        level: 2,
        name: "The people at your dealership could not be loaded",
      }),
    ).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await groupHeadings()).toEqual(["Active (2)"]);
    expect(peopleReads(fake)).toHaveLength(1);
  });

  it("A_refused_read_offers_no_Try_again", async () => {
    renderPage([dana], "dealer", { caller: "dealerUser" });
    expect(
      await screen.findByRole("heading", {
        level: 2,
        name: "You do not have access to this right now",
      }),
    ).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Try again" })).not.toBeInTheDocument();
  });

  it("Dealer_mode_reads_once_per_visit_and_never_polls", async () => {
    const user = userEvent.setup();
    const { fake, queryClient } = renderPage([dana, avery], "dealer", {}, [], true);
    expect(await groupHeadings()).toEqual(["Active (2)"]);
    expect(peopleReads(fake)).toHaveLength(1);
    const listQueries = () => queryClient.getQueryCache().findAll({ queryKey: [...peopleListKey(dealerKeySource)] });
    expect(listQueries()).toHaveLength(1);
    expect((listQueries()[0]?.options as { refetchInterval?: unknown } | undefined)?.refetchInterval).toBe(false);
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    await waitFor(() => {
      expect(listQueries()).toEqual([]);
    });
    await user.click(screen.getByRole("button", { name: "Open the page" }));
    expect(await groupHeadings()).toEqual(["Active (2)"]);
    await waitFor(() => {
      expect(peopleReads(fake)).toHaveLength(2);
    });
  });

  it("The_list_key_is_the_areas_key_for_the_list_read", async () => {
    renderPage([dana], "dealer", {}, [], true);
    await groupHeadings();
    const key = adminKey(dealerKeySource, "/api/admin/people");
    expect(screen.getByText(`List key: ${JSON.stringify(key)}`)).toBeInTheDocument();
    expect(key).toEqual(["admin", "dealer", tenantId, "self", "/api/admin/people"]);
  });

  describe("viewing as the dealer", () => {
    it("Is_read_only_with_one_read_carrying_the_session_and_no_write", async () => {
      const { fake } = renderPage(everyone, "viewAs");
      expect(await groupHeadings()).toEqual(["Active (3)", "Invited (2)", "Deactivated (2)"]);
      // No invite control, no "You" (staff are nobody on the list), names still lead to the read-only person page.
      expect(screen.queryByRole("link", { name: "Invite a person" })).not.toBeInTheDocument();
      expect(screen.queryByText("You")).not.toBeInTheDocument();
      expect(screen.getByRole("link", { name: "Avery Example" })).toHaveAttribute("href", paths.viewAs(tenantId).person(avery.id));
      await waitFor(() => {
        expect(fake.requests).toHaveLength(1);
      });
      expect(fake.requests.map((r) => `${r.method} ${r.path}`)).toEqual(["GET /api/admin/people"]);
      expect(fake.impersonatedRequests()).toEqual(fake.requests);
      expect(fake.requests.every((r) => r.tenantHeader === tenantId && r.sessionHeader === fakeSessionId(1))).toBe(true);
      expect(fake.requests.some((r) => r.method !== "GET")).toBe(false);
      expect(await axe(document.body)).toHaveNoViolations();
    });

    it("A_revisit_within_five_minutes_reads_nothing_more", async () => {
      const user = userEvent.setup();
      const { fake } = renderPage([dana, avery], "viewAs", {}, [], true);
      expect(await groupHeadings()).toEqual(["Active (2)"]);
      await user.click(screen.getByRole("button", { name: "Leave the page" }));
      await user.click(screen.getByRole("button", { name: "Open the page" }));
      expect(await groupHeadings()).toEqual(["Active (2)"]);
      expect(fake.requests.map((r) => `${r.method} ${r.path}`)).toEqual(["GET /api/admin/people"]);
    });

    it("One_person_has_no_invitation_line", async () => {
      renderPage([dana], "viewAs");
      expect(await groupHeadings()).toEqual(["Active (1)"]);
      expect(screen.queryByText(/You are the only person here/)).not.toBeInTheDocument();
      expect(screen.queryByRole("link", { name: /Invite/ })).not.toBeInTheDocument();
    });

    it("Never_invites_a_colleague_even_if_the_answer_says_you", async () => {
      // The server never marks anyone as staff's "you"; if an answer did, the page still offers nothing (canManagePeople is false).
      const answer = http.get("/api/admin/people", () => HttpResponse.json([{ ...dana, isYou: true }]));
      renderPage([dana], "viewAs", {}, [answer]);
      expect(await groupHeadings()).toEqual(["Active (1)"]);
      expect(screen.getByText("You")).toBeInTheDocument();
      expect(screen.queryByText(/You are the only person here/)).not.toBeInTheDocument();
      expect(screen.queryByRole("link", { name: "Invite a colleague" })).not.toBeInTheDocument();
    });

    it("No_one_at_all_says_so", async () => {
      renderPage([], "viewAs");
      expect(await screen.findByText("No one is listed yet.")).toBeInTheDocument();
      expect(screen.queryByRole("heading", { level: 2 })).not.toBeInTheDocument();
    });

    it("A_failed_read_is_not_retried_by_itself", async () => {
      let failures = 1;
      const failing = http.get("/api/admin/people", () => {
        if (failures === 0) return undefined;
        failures -= 1;
        return problemResponse(503, "unavailable", "The service is unavailable.");
      });
      const user = userEvent.setup();
      const { fake } = renderPage([dana], "viewAs", {}, [failing]);
      expect(
        await screen.findByRole("heading", {
          level: 2,
          name: "The people at your dealership could not be loaded",
        }),
      ).toBeInTheDocument();
      expect(failures).toBe(0);
      await user.click(screen.getByRole("button", { name: "Try again" }));
      expect(await groupHeadings()).toEqual(["Active (1)"]);
      expect(fake.requests).toHaveLength(1);
    });
  });

  it("Is_the_people_page_of_the_area", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", admin: true, session: "full" }).handlers);
    server.use(
      ...fakeAdminServer({
        tenantId,
        caller: "dealerAdmin",
        people: fakePeople({ people: [dana, avery], youId: fakePersonId(1) }),
      }).handlers,
    );
    const routeTable = withRouteElement(
      routes,
      paths.admin.overview,
      <RequireDealerAdmin>
        <DealerAdminProvider>
          <AdminShell today={new Date(2026, 11, 13, 9, 30)} />
        </DealerAdminProvider>
      </RequireDealerAdmin>,
    );
    renderApp(paths.admin.people, undefined, { routes: routeTable });
    expect(await screen.findByRole("heading", { level: 1, name: "People" })).toBeInTheDocument();
    expect(await groupHeadings()).toEqual(["Active (2)"]);
    const menu = screen.getByRole("navigation", { name: "Main menu" });
    expect(within(menu).getByRole("link", { name: "People" })).toHaveAttribute("aria-current", "page");
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
