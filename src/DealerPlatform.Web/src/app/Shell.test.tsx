import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { useState } from "react";
import { useNavigate } from "react-router";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { useToast } from "../ui";
import { fakeAccountServer, fakeEmail, fakePassword, fakeTotp } from "../test/fakeAccount";
import { fakeLimits } from "../test/fixtures/limits";
import { anyDealerOnboarding } from "../test/fixtures/onboarding";
import { fakeSettings } from "../test/fixtures/settings";
import { fakeDealer, tenantDetail } from "../test/fixtures/tenants";
import { renderApp } from "../test/renderApp";
import { BackButton } from "../test/BackButton";
import { withRouteElement } from "../test/routeTable";
import { server } from "../test/server";
import { appSettled } from "../test/settled";
import { paths } from "./paths";
import { routes } from "./routes";
import { usePageTitle } from "./usePageTitle";

const tenantId = "00000000-0000-4000-8000-0000000000d1";

/** Test helpers: Back, and a router navigation to the new-dealer page. */
function TestNavigation() {
  const navigate = useNavigate();
  return (
    <>
      <BackButton />
      <button type="button" onClick={() => void navigate(paths.newDealer)}>
        Test go to new
      </button>
    </>
  );
}

function signedInStaff() {
  const fake = fakeAccountServer({ kind: "staff", session: "full" });
  server.use(...fake.handlers);
  server.use(...anyDealerOnboarding()); // the texting tab, which a dealer's page opens on
  return fake;
}

describe("Shell", () => {
  it("Staff_see_the_shell_and_menu", async () => {
    signedInStaff();
    const app = renderApp("/dealers");
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();

    // One main landmark, a labelled navigation landmark with the current item marked.
    expect(screen.getAllByRole("main")).toHaveLength(1);
    const menu = screen.getByRole("navigation", { name: "Main menu" });
    const dealers = within(menu).getByRole("link", { name: "Dealers" });
    expect(dealers).toHaveAttribute("href", "/dealers");
    expect(dealers).toHaveAttribute("aria-current", "page");

    // "Dealer chat" opens the inbox; with nobody waiting it shows no count, and nothing says it is unavailable.
    const chat = within(menu).getByRole("link", { name: "Dealer chat" });
    expect(chat).toHaveAttribute("href", "/chats");
    expect(chat).not.toHaveAttribute("aria-current");
    expect(within(menu).getAllByRole("link").map((link) => link.textContent)).toEqual(["Dealers", "Dealer chat"]);
    expect(within(menu).queryByText(/not available yet/)).not.toBeInTheDocument();

    // The operator's own address, and sign out.
    expect(screen.getByText(fakeEmail.staff)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Sign out" })).toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("marks the menu item current on pages under it and on none elsewhere", async () => {
    signedInStaff();
    renderApp(paths.newDealer);
    expect(await screen.findByRole("heading", { level: 1, name: "New dealer" })).toBeInTheDocument();
    const dealers = within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Dealers" });
    // A page inside the section: the section is current, but this is not the page itself.
    expect(dealers).toHaveAttribute("aria-current", "true");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Skip_link_moves_focus_to_main", async () => {
    signedInStaff();
    renderApp("/dealers");
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    await appSettled();
    const user = userEvent.setup();
    // On a fresh load focus stays at the top of the document, so the skip link is the first thing Tab reaches.
    expect(document.body).toHaveFocus();
    await user.tab();
    const skip = screen.getByRole("link", { name: "Skip to main content" });
    expect(skip).toHaveFocus();
    expect(skip).toHaveAttribute("href", "#main-content");
    await user.keyboard("{Enter}");
    const main = screen.getByRole("main");
    expect(main).toHaveAttribute("id", "main-content");
    expect(main).toHaveFocus();
    // The next Tab does not go back through the menu.
    await user.tab();
    expect(screen.getByRole("navigation", { name: "Main menu" }).contains(document.activeElement)).toBe(false);
  });

  it("going Back to the first page the app loaded moves focus to its heading", async () => {
    signedInStaff();
    renderApp("/dealers", <TestNavigation />);
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Test go to new" }));
    const newHeading = await screen.findByRole("heading", { level: 1, name: "New dealer" });
    await waitFor(() => {
      expect(newHeading).toHaveFocus();
    });
    await user.click(screen.getByRole("button", { name: "Test back" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Dealers" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
  });

  it("going Back to a first page reached through the / redirect moves focus to its heading", async () => {
    signedInStaff();
    const app = renderApp("/", <TestNavigation />);
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    expect(app.location()).toBe("/dealers");
    await appSettled();
    // A fresh load still leaves focus alone.
    expect(document.body).toHaveFocus();
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Test go to new" }));
    await screen.findByRole("heading", { level: 1, name: "New dealer" });
    await user.click(screen.getByRole("button", { name: "Test back" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Dealers" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
  });

  it("Title_updates_on_navigation", async () => {
    signedInStaff();
    renderApp(paths.newDealer);
    await screen.findByRole("heading", { level: 1, name: "New dealer" });
    await waitFor(() => {
      expect(document.title).toBe("New dealer · DealerDynamo");
    });
    // The first page is not announced: the browser reads the title of a freshly loaded page itself.
    expect(screen.getByTestId("page-announcer")).toBeEmptyDOMElement();

    const user = userEvent.setup();
    await user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Dealers" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Dealers" });
    await waitFor(() => {
      expect(document.title).toBe("Dealers · DealerDynamo");
    });
    // Focus moves to the new page's heading, which announces it; the live region stays quiet so the name is not read twice.
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    const announcer = screen.getByTestId("page-announcer");
    expect(announcer).toHaveAttribute("aria-live", "polite");
    expect(announcer).toBeEmptyDOMElement();
  });

  it("announces the page name through the live region when no heading can take focus", async () => {
    signedInStaff();
    function NoHeadingYet() {
      usePageTitle("Test page");
      return <p>Loading the test page</p>;
    }
    function GoToNew() {
      const navigate = useNavigate();
      return (
        <button type="button" onClick={() => void navigate(paths.newDealer)}>
          Test go to new
        </button>
      );
    }
    renderApp("/dealers", <GoToNew />, { routes: withRouteElement(routes, "/dealers/new", <NoHeadingYet />) });
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    await userEvent.setup().click(screen.getByRole("button", { name: "Test go to new" }));
    await waitFor(() => {
      expect(screen.getByRole("main")).toHaveFocus();
    });
    expect(screen.getByTestId("page-announcer")).toHaveTextContent("Test page");
    await waitFor(() => {
      expect(document.title).toBe("Test page · DealerDynamo");
    });
  });

  it("moves focus to the page heading after signing in", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    renderApp("/sign-in");
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText(/^Email address/), fakeEmail.staff);
    await user.type(screen.getByLabelText(/^Password/), fakePassword);
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    await user.type(await screen.findByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Continue" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Dealers" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
  });

  it("does not move focus or announce when only the query string changes", async () => {
    signedInStaff();
    function Filter() {
      const navigate = useNavigate();
      return (
        <button type="button" onClick={() => void navigate("/dealers?status=trial")}>
          Test filter
        </button>
      );
    }
    const app = renderApp("/dealers/new", <Filter />);
    await screen.findByRole("heading", { level: 1, name: "New dealer" });
    const user = userEvent.setup();
    await user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Dealers" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Dealers" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });

    // A filter written into the address bar, as the dealer list does: same page, so focus stays where the person is.
    const filter = screen.getByRole("button", { name: "Test filter" });
    await user.click(filter);
    await waitFor(() => {
      expect(app.location()).toBe("/dealers?status=trial");
    });
    expect(filter).toHaveFocus();
    expect(document.title).toBe("Dealers · DealerDynamo");
  });

  it("opens /dealers/:tenantId on the texting tab and shows not found for an id that is not a dealer id", async () => {
    const fake = signedInStaff();
    server.use(...fakeDealer(tenantDetail({ id: tenantId, name: "Example Fictional Motors" })).handlers);
    const app = renderApp(paths.dealer(tenantId));
    await waitFor(() => {
      expect(app.location()).toBe(`/dealers/${tenantId}/texting`);
    });
    expect(await screen.findByRole("heading", { level: 2, name: "Texting" })).toBeInTheDocument();
    app.unmount();

    const second = renderApp("/dealers/not-a-dealer-id/texting");
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Main menu" })).toBeInTheDocument();
    expect(second.location()).toBe("/dealers/not-a-dealer-id/texting");
    // Only the role probe: no request for the dealer.
    expect(fake.requests.every((r) => r.path === "/ops/me")).toBe(true);
  });

  it.each([
    ["texting", "Texting"],
    ["email", "Email"],
    ["limits", "Contract limits"],
    ["settings", "Settings"],
  ])("has a staff page at /dealers/:tenantId/%s", async (tab, title) => {
    signedInStaff();
    server.use(...fakeDealer(tenantDetail({ id: tenantId, name: "Example Fictional Motors" })).handlers);
    server.use(...fakeLimits(tenantId).handlers); // the contract limits tab reads its limits
    server.use(...fakeSettings(tenantId).handlers); // the settings tab reads its settings and lead sources
    renderApp(`/dealers/${tenantId}/${tab}`);
    expect(await screen.findByRole("heading", { level: 1, name: "Example Fictional Motors" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 2, name: title })).toBeInTheDocument();
    await waitFor(() => {
      expect(document.title).toBe(`Example Fictional Motors · ${title} · DealerDynamo`);
    });
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("signs out from the menu, showing that it is working", async () => {
    let release: () => void = () => undefined;
    const fake = fakeAccountServer({ kind: "staff", session: "full" });
    server.use(
      http.post("/api/account/logout", async () => {
        await new Promise<void>((resolve) => {
          release = resolve;
        });
        fake.state.session = "none";
        return new HttpResponse(null, { status: 204 });
      }),
      ...fake.handlers,
    );
    const app = renderApp("/dealers");
    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Sign out" }));
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Sign out" })).toHaveAttribute("aria-disabled", "true");
    });
    release();
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    expect(app.location()).toBe("/sign-in");
  });

  it("when a focused toast closes and its opener is gone, focus goes to main without changing main", async () => {
    signedInStaff();
    // The opener goes away once it has shown the toast, so there is nowhere to return focus to.
    function Toaster() {
      const toast = useToast();
      const [shown, setShown] = useState(true);
      return shown ? (
        <button
          type="button"
          onClick={() => {
            toast.show("Test saved.");
            setShown(false);
          }}
        >
          Test toast
        </button>
      ) : null;
    }
    renderApp("/dealers", <Toaster />);
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    const main = screen.getByRole("main");
    expect(main).toHaveAttribute("tabindex", "-1");
    // No toasts: no empty "Notifications" landmark.
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Test toast" }));
    const region = screen.getByRole("region", { name: "Notifications" });
    within(region).getByRole("button", { name: "Close" }).focus();
    await user.keyboard("{Enter}");
    expect(main).toHaveFocus();
    expect(main).toHaveAttribute("tabindex", "-1");
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
  });
});
