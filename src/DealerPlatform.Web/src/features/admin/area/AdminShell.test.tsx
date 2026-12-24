import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { adminPages, paths, routePatterns } from "../../../app/paths";
import shellStyles from "../../../app/Shell.module.css";
import { adminAreaRoutes, routes } from "../../../app/routes";
import { ViewAsTestArea } from "../../../test/adminArea";
import { declareNoChat } from "../../../test/chatSilence";
import { fakeAccountServer, fakeEmail, fakeMe } from "../../../test/fakeAccount";
import { fakeAdminServer, fakeSessionId, liveSession } from "../../../test/fixtures/admin";
import { renderApp } from "../../../test/renderApp";
import { server } from "../../../test/server";
import { appSettled } from "../../../test/settled";
import { AdminShell } from "./AdminShell";

const tenantId = fakeMe.tenantId;
const dealerName = "Example Fictional Motors Group";
const pageNames = ["Overview", "People", "Onboarding progress", "Messaging providers", "Messaging settings", "Contract and limits", "Usage", "History"];

function signedInAdmin() {
  server.use(...fakeAccountServer({ kind: "dealerUser", admin: true, session: "full" }).handlers);
  const area = fakeAdminServer({ tenantId, caller: "dealerAdmin", name: dealerName });
  server.use(...area.handlers);
  return area;
}

/** The side menu's frame (product line, menu, account). */
async function sidebarOf(): Promise<HTMLElement> {
  const header = (await screen.findByRole("navigation", { name: "Main menu" })).closest("header");
  if (header === null) throw new Error("No side menu.");
  return header;
}

describe("AdminShell", () => {
  it("Menu_shows_the_dealers_name_and_nine_entries", async () => {
    signedInAdmin();
    renderApp(paths.admin.overview);
    const sidebar = await sidebarOf();
    expect(await within(sidebar).findByText(dealerName)).toBeInTheDocument();
    expect(within(sidebar).getByText(dealerName).closest("p")).toHaveTextContent(`${dealerName} Admin`);

    const menu = screen.getByRole("navigation", { name: "Main menu" });
    const items = within(menu).getAllByRole("listitem");
    expect(items).toHaveLength(9);
    const links = within(menu).getAllByRole("link");
    expect(links.map((link) => link.textContent)).toEqual([...pageNames, "Chat"]);
    expect(links.map((link) => link.getAttribute("href"))).toEqual([...adminPages.map((entry) => paths.admin[entry.page]), "/chat"]);
    // The overview is the current page; no other entry is marked (the overview is the area's root, not a section around them).
    expect(within(menu).getByRole("link", { name: "Overview" })).toHaveAttribute("aria-current", "page");
    expect(links.filter((link) => link.hasAttribute("aria-current"))).toHaveLength(1);
    // The ninth entry is the way into the dealership's chat (the route table's `chatEntry`), never the current page here.
    expect(within(menu).getByRole("link", { name: "Chat" })).not.toHaveAttribute("aria-current");

    // Dealer mode: the signed-in person and Sign out; no banner.
    expect(screen.getByText(fakeEmail.dealerUser)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Sign out" })).toBeInTheDocument();
    const frame = screen.getByRole("main").parentElement;
    expect([...(frame?.children ?? [])].map((child) => child.tagName)).toEqual(["A", "HEADER", "MAIN"]);
    // Only a frame with a banner gets the banner layout (fixed height, only the page scrolls).
    expect(frame).toHaveClass(shellStyles.layout ?? "");
    expect(frame).not.toHaveClass(shellStyles.layoutWithBanner ?? "");
    expect(screen.getAllByRole("main")).toHaveLength(1);
    expect(await axe(document.body)).toHaveNoViolations();
    // The presence update sent on arrival must not reach the next test, which may allow no chat request.
    await appSettled();
  });

  it("shows the entries at once with a neutral name line while the overview loads", async () => {
    const area = signedInAdmin();
    const held = area.hold("GET", "/api/admin/overview");
    renderApp(paths.admin.history);
    expect(await screen.findByRole("heading", { level: 1, name: "History" })).toBeInTheDocument();
    await held.arrived;
    const menu = screen.getByRole("navigation", { name: "Main menu" });
    expect(within(menu).getAllByRole("link")).toHaveLength(9);
    expect(screen.getByText("Your dealership").closest("p")).toHaveTextContent("Your dealership Admin");
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    expect(await within(await sidebarOf()).findByText(dealerName)).toBeInTheDocument();
    expect(screen.queryByText("Your dealership")).not.toBeInTheDocument();
    // The presence update sent on arrival must not reach the next test, which may allow no chat request.
    await appSettled();
  });

  it("Page_change_moves_focus_to_the_heading", async () => {
    signedInAdmin();
    renderApp(paths.admin.overview);
    const overview = await screen.findByRole("heading", { level: 1, name: "Overview" });
    // A fresh load leaves focus alone (the skip link stays the first Tab stop).
    expect(overview).not.toHaveFocus();
    const user = userEvent.setup();
    const menu = screen.getByRole("navigation", { name: "Main menu" });

    for (const name of ["Messaging providers", "Usage", "Overview"]) {
      await user.click(within(menu).getByRole("link", { name }));
      const heading = await screen.findByRole("heading", { level: 1, name });
      await waitFor(() => {
        expect(heading).toHaveFocus();
      });
      await waitFor(() => {
        expect(document.title).toBe(`${name} · DealerDynamo`);
      });
      expect(within(menu).getByRole("link", { name })).toHaveAttribute("aria-current", "page");
      // One h1, the shell's.
      expect(screen.getAllByRole("heading", { level: 1 })).toHaveLength(1);
    }
    expect(await axe(document.body)).toHaveNoViolations();
    // The presence update sent on arrival must not reach the next test, which may allow no chat request.
    await appSettled();
  });

  it("shows the area's not-found page for an address under it that is no page", async () => {
    signedInAdmin();
    renderApp("/admin/not-a-page");
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(screen.getAllByRole("heading", { level: 1 })).toHaveLength(1);
    expect(screen.getByRole("navigation", { name: "Main menu" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    // The presence update sent on arrival must not reach the next test, which may allow no chat request.
    await appSettled();
  });

  it("Renders_for_staff_viewing_as_the_dealer", async () => {
    declareNoChat();
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    const area = fakeAdminServer({ tenantId, caller: "operator", name: dealerName, sessions: [liveSession(1)] });
    server.use(...area.handlers);
    // As Task 10 will mount it: the area's routes under /view-as/:tenantId, inside the view-as provider, with the banner.
    const table = [
      {
        path: routePatterns.viewAs,
        element: (
          <ViewAsTestArea tenantId={tenantId} sessionId={fakeSessionId(1)}>
            <AdminShell banner={<p>Test banner: viewing as the dealer</p>} />
          </ViewAsTestArea>
        ),
        children: adminAreaRoutes,
      },
      ...routes,
    ];
    const viewAs = paths.viewAs(tenantId);
    renderApp(viewAs.overview, undefined, { routes: table });
    expect(await screen.findByRole("heading", { level: 2, name: dealerName })).toBeInTheDocument();

    const menu = screen.getByRole("navigation", { name: "Main menu" });
    expect(within(menu).getAllByRole("link").map((link) => link.getAttribute("href"))).toEqual(adminPages.map((entry) => viewAs[entry.page]));
    // No chat while viewing as the dealer.
    expect(within(menu).getAllByRole("listitem")).toHaveLength(8);
    expect(within(menu).queryByRole("link", { name: /Chat/ })).not.toBeInTheDocument();
    expect(within(menu).getByRole("link", { name: "Overview" })).toHaveAttribute("aria-current", "page");
    // No sign-out and no signed-in person line: the staff member's session is not the dealer's.
    expect(screen.queryByRole("button", { name: "Sign out" })).not.toBeInTheDocument();
    expect(screen.queryByText(/Signed in as/)).not.toBeInTheDocument();
    // The banner: full width, after the skip link, before the menu.
    const frame = screen.getByRole("main").parentElement;
    expect([...(frame?.children ?? [])].map((child) => child.tagName)).toEqual(["A", "SECTION", "HEADER", "MAIN"]);
    expect(frame?.children[1]).toHaveTextContent("Test banner: viewing as the dealer");
    expect(frame).toHaveClass(shellStyles.layoutWithBanner ?? "");
    expect(screen.getByRole("region", { name: "Viewing as the dealer" })).toBe(frame?.children[1]);
    // The overview was read once, as the dealer, with both headers.
    await appSettled();
    expect(area.requests.filter((r) => r.path === "/api/admin/overview")).toHaveLength(1);
    expect(area.impersonatedRequests().every((r) => r.tenantHeader === tenantId && r.sessionHeader === fakeSessionId(1))).toBe(true);
    expect(await axe(document.body)).toHaveNoViolations();

    const user = userEvent.setup();
    await user.click(within(menu).getByRole("link", { name: "Contract and limits" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Contract and limits" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
  });
});
