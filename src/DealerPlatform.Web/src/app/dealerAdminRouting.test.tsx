import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { fakeAccountServer, fakeEmail, fakeMe, fakePassword, fakeTotp } from "../test/fakeAccount";
import { adminAccessLostTitle } from "./adminAccessNotice";
import { fakeAdminServer } from "../test/fixtures/admin";
import { fakePersonId } from "../test/fixtures/people";
import { renderApp } from "../test/renderApp";
import { server } from "../test/server";
import { appSettled } from "../test/settled";
import { paths } from "./paths";
import { rememberReturnPath, returnPathFor } from "./returnPath";

const tenantId = fakeMe.tenantId;
const dealerName = "Example Fictional Motors Group";

async function signIn(email: string) {
  const user = userEvent.setup();
  await user.type(await screen.findByLabelText(/^Email address/), email);
  await user.type(screen.getByLabelText(/^Password/), fakePassword);
  await user.click(screen.getByRole("button", { name: "Sign in" }));
  await user.type(await screen.findByLabelText(/^Code/), fakeTotp);
  await user.click(screen.getByRole("button", { name: "Continue" }));
}

/** A dealership user (administrator or not) and the dealer area's fake server, answering as the server does for that caller. */
function dealer({ admin, session = "full" }: { admin: boolean; session?: "none" | "full" }) {
  const account = fakeAccountServer({ kind: "dealerUser", admin, session });
  const area = fakeAdminServer({ tenantId, caller: admin ? "dealerAdmin" : "dealerUser", name: dealerName });
  server.use(...account.handlers, ...area.handlers);
  return { account, area };
}

/** Records whether the area's menu (not the chat area's) was ever in the page, however briefly. */
function watchForAreaMenu() {
  const seen = { menu: false };
  const menu = 'nav[aria-label="Main menu"] a[href="/admin/onboarding"]';
  // Every added node is inspected, so a menu inserted and removed again before the observer runs is still seen.
  const observer = new MutationObserver((mutations) => {
    for (const mutation of mutations) {
      for (const node of mutation.addedNodes) {
        if (node instanceof Element && (node.matches(menu) || node.querySelector(menu) !== null)) seen.menu = true;
      }
    }
  });
  observer.observe(document.body, { childList: true, subtree: true });
  return {
    seen,
    stop: () => {
      observer.disconnect();
    },
  };
}

/** Holds every `GET /api/me` until released (falling through to the fake account's own handler afterwards). */
function holdMe() {
  let release: () => void = () => undefined;
  const released = new Promise<void>((resolve) => {
    release = resolve;
  });
  let arrived = 0;
  server.use(
    http.get("/api/me", async () => {
      arrived += 1;
      await released;
      return undefined;
    }),
  );
  return { release, arrived: () => arrived };
}

describe("dealer administrators' routing", () => {
  it("Admin_lands_on_the_area_after_sign_in", async () => {
    dealer({ admin: true, session: "none" });
    const app = renderApp(paths.signIn);
    await signIn(fakeEmail.dealerUser);
    const heading = await screen.findByRole("heading", { level: 1, name: "Overview" });
    expect(app.location()).toBe("/admin");
    // Arriving in the area (not a fresh load) focuses its heading.
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(await screen.findByRole("heading", { level: 2, name: dealerName })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Non_admin_lands_on_chat", async () => {
    for (const start of ["/", paths.admin.overview, paths.admin.usage, "/admin/not-a-page"]) {
      const { area } = dealer({ admin: false });
      const watch = watchForAreaMenu();
      const app = renderApp(start);
      expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
      expect(app.location()).toBe("/chat");
      // Never had the right: no "no longer" notice.
      expect(screen.queryByText(/no longer have access/)).not.toBeInTheDocument();
      await appSettled();
      watch.stop();
      // No flash of the area and no area request.
      expect(watch.seen.menu).toBe(false);
      expect(area.requests).toEqual([]);
      expect(app.queryClient.getQueryCache().findAll({ queryKey: ["admin"] })).toHaveLength(0);
      app.unmount();
    }
  });

  it("Admin_opening_welcome_is_sent_to_the_area", async () => {
    for (const start of ["/welcome", paths.home]) {
      dealer({ admin: true });
      const app = renderApp(start);
      expect(await screen.findByRole("heading", { level: 1, name: "Overview" })).toBeInTheDocument();
      expect(app.location()).toBe("/admin");
      expect(screen.queryByRole("link", { name: "Administration" })).not.toBeInTheDocument();
      app.unmount();
    }
  });

  it("Staff_cannot_open_the_dealer_paths", async () => {
    for (const start of [paths.admin.overview, paths.admin.providers]) {
      server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
      const area = fakeAdminServer({ tenantId, caller: "operator" });
      server.use(...area.handlers);
      const app = renderApp(start);
      expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
      expect(app.location()).toBe("/dealers");
      await appSettled();
      expect(area.requests).toEqual([]);
      app.unmount();
    }
  });

  describe("Return_path_into_the_area_is_kept_for_an_admin_only", () => {
    it("a signed-out visitor's page in the area is offered to administrators only", async () => {
      dealer({ admin: true, session: "none" });
      const app = renderApp(paths.admin.usage);
      expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
      expect(returnPathFor({ role: "dealerUser", id: "test-any-user", admin: true })).toBe("/admin/usage");
      expect(returnPathFor({ role: "dealerUser", id: "test-any-user", admin: false })).toBeUndefined();
      expect(returnPathFor({ role: "dealerUser", id: "test-any-user" })).toBeUndefined();
      expect(returnPathFor({ role: "staff", id: "test-any-operator" })).toBeUndefined();
      await signIn(fakeEmail.dealerUser);
      expect(await screen.findByRole("heading", { level: 1, name: "Usage" })).toBeInTheDocument();
      expect(app.location()).toBe("/admin/usage");
    });

    it("a dealership user who is not an administrator goes to their own start page instead", async () => {
      const { area } = dealer({ admin: false, session: "none" });
      const app = renderApp(paths.admin.limits);
      await screen.findByRole("heading", { level: 1, name: "Sign in" });
      await signIn(fakeEmail.dealerUser);
      expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
      expect(app.location()).toBe("/chat");
      expect(app.locations.filter((l) => l.startsWith("/admin"))).toEqual(["/admin/limits"]);
      expect(area.requests).toEqual([]);
    });

    it("a session's own page is offered only to that same user while still an administrator", () => {
      rememberReturnPath({ pathname: "/admin/limits", search: "", hash: "" }, "dealerUser", "test-user-a");
      expect(returnPathFor({ role: "dealerUser", id: "test-user-a", admin: true })).toBe("/admin/limits");
      expect(returnPathFor({ role: "dealerUser", id: "test-user-a", admin: false })).toBeUndefined();
      expect(returnPathFor({ role: "dealerUser", id: "test-user-b", admin: true })).toBeUndefined();
      // Matched as the router matches: decoded and in any case.
      rememberReturnPath({ pathname: "/ADMIN/usage", search: "", hash: "" }, "dealerUser");
      expect(returnPathFor({ role: "dealerUser", id: "test-user-a", admin: false })).toBeUndefined();
      // Other pages are unaffected.
      rememberReturnPath({ pathname: "/chat", search: "", hash: "" }, "dealerUser");
      expect(returnPathFor({ role: "dealerUser", id: "test-user-a", admin: false })).toBe("/chat");
    });
  });

  it("Losing_admin_on_a_person_page_ends_at_chat_with_the_notice", async () => {
    // Final review C5: the person page reads the People list; a refused read there is handled like any page of the area.
    const { account, area } = dealer({ admin: true });
    const app = renderApp(paths.admin.person(fakePersonId(1)));
    expect(await screen.findByRole("heading", { level: 1, name: "Dana Example" })).toBeInTheDocument();

    account.state.admin = false;
    area.setCaller("dealerUser");
    void app.queryClient.invalidateQueries({ queryKey: ["admin"] });

    const colleagues = await screen.findByRole("heading", { level: 1, name: "Colleagues" });
    expect(app.location()).toBe("/chat");
    expect(screen.getByText("You no longer have access to the administration area")).toBeInTheDocument();
    expect(colleagues).toHaveAccessibleDescription(/You no longer have access to the administration area/);
  });

  it("Losing_admin_mid_visit_is_explained", async () => {
    const { account, area } = dealer({ admin: true });
    const app = renderApp(paths.admin.providers);
    expect(await screen.findByRole("heading", { level: 1, name: "Messaging providers" })).toBeInTheDocument();
    await screen.findByText(dealerName);

    // The right is removed on the server; the area's next read finds out.
    account.state.admin = false;
    area.setCaller("dealerUser");
    const me = holdMe();
    void app.queryClient.invalidateQueries({ queryKey: ["admin"] });

    // In place of the page and the menu: the plain explanation with a way home, its heading focused. Never an error page.
    const heading = await screen.findByRole("heading", { level: 1, name: "You no longer have access to the administration area" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(screen.getByRole("link", { name: "Go to your start page" })).toHaveAttribute("href", "/");
    expect(screen.queryByRole("navigation", { name: "Main menu" })).not.toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    // Who the person is gets checked again, once.
    await waitFor(() => {
      expect(me.arrived()).toBe(1);
    });

    me.release();
    const colleagues = await screen.findByRole("heading", { level: 1, name: "Colleagues" });
    expect(app.location()).toBe("/chat");
    const notice = screen.getByText("You no longer have access to the administration area");
    expect(notice).toBeInTheDocument();
    await waitFor(() => {
      expect(colleagues).toHaveFocus();
    });
    expect(colleagues).toHaveAccessibleDescription(/You no longer have access to the administration area/);
    expect(await axe(document.body)).toHaveNoViolations();
    // The notice is said once: its router state is cleared, so a reload or Back does not repeat it.
    await waitFor(() => {
      expect(app.locationState()).toBeNull();
    });
    await appSettled();
    expect(app.queryClient.getQueryCache().findAll({ queryKey: ["admin"] })).toHaveLength(0);
    expect(account.requests.filter((r) => r.path === "/api/me")).toHaveLength(2);
  });

  it("Another_user_signing_in_after_a_lost_access_redirect_gets_no_notice", async () => {
    const { account, area } = dealer({ admin: true });
    const app = renderApp(paths.admin.overview);
    expect(await screen.findByRole("heading", { level: 2, name: dealerName })).toBeInTheDocument();
    account.state.admin = false;
    area.setCaller("dealerUser");
    void app.queryClient.invalidateQueries({ queryKey: ["admin"] });
    expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
    expect(screen.getByText(adminAccessLostTitle)).toBeInTheDocument();

    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Sign out" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    // Someone else signs in on the same browser.
    server.use(...fakeAccountServer({ kind: "dealerUser", accountId: "00000000-0000-4000-8000-0000000000b2" }).handlers);
    await signIn(fakeEmail.dealerUser);
    expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
    expect(app.location()).toBe("/chat");
    expect(screen.queryByText(adminAccessLostTitle)).not.toBeInTheDocument();
    expect(app.locationState()).toBeNull();
  });

  it("Still_an_administrator_after_the_recheck_offers_try_again", async () => {
    const { account, area } = dealer({ admin: true });
    const app = renderApp(paths.admin.usage);
    expect(await screen.findByRole("heading", { level: 1, name: "Usage" })).toBeInTheDocument();
    await screen.findByText(dealerName);

    // The area refuses (the server's permission cache lags) while /api/me still says administrator.
    area.setCaller("dealerUser");
    void app.queryClient.invalidateQueries({ queryKey: ["admin"] });
    const heading = await screen.findByRole("heading", { level: 1, name: "We could not open the administration area" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(screen.getByText("Try again in a minute.")).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Go to your start page" })).not.toBeInTheDocument();
    expect(app.location()).toBe("/admin/usage");
    expect(account.requests.filter((r) => r.path === "/api/me")).toHaveLength(2);
    expect(await axe(document.body)).toHaveNoViolations();

    // The server allows again: Try again shows the area.
    area.setCaller("dealerAdmin");
    await userEvent.setup().click(screen.getByRole("button", { name: "Try again" }));
    const usage = await screen.findByRole("heading", { level: 1, name: "Usage" });
    await waitFor(() => {
      expect(usage).toHaveFocus();
    });
    expect(screen.getByRole("navigation", { name: "Main menu" })).toBeInTheDocument();
    expect(await screen.findByText(dealerName)).toBeInTheDocument();
    await appSettled();
    expect(screen.queryByText("We could not open the administration area")).not.toBeInTheDocument();
  });

  it("A_refused_account_mid_visit_gets_the_access_denied_page", async () => {
    const { account, area } = dealer({ admin: true });
    const app = renderApp(paths.admin.overview);
    expect(await screen.findByRole("heading", { level: 2, name: dealerName })).toBeInTheDocument();

    // The dealer is suspended: every request of its users is refused 403 tenant-access-denied, /api/me included.
    area.setStatus("Suspended");
    account.state.refused = true;
    void app.queryClient.invalidateQueries({ queryKey: ["admin"] });

    expect(await screen.findByRole("heading", { level: 1, name: "You cannot use this page" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Sign out" })).toBeInTheDocument();
    expect(screen.queryByText(/no longer have access to the administration area/)).not.toBeInTheDocument();
    await appSettled();
    expect(account.requests.filter((r) => r.path === "/api/me")).toHaveLength(2);
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
