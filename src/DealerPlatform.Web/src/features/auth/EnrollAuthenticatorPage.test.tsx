import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import {
  fakeAccountServer,
  fakeAuthenticatorUri,
  fakeEmail,
  fakePassword,
  fakeRecoveryCodes,
  fakeSharedKey,
  fakeTotp,
} from "../../test/fakeAccount";
import { problemResponse } from "../../test/handlers";
import { useAuth } from "../../app/useAuth";
import { routes } from "../../app/routes";
import { BackButton } from "../../test/BackButton";
import { renderApp } from "../../test/renderApp";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { appSettled } from "../../test/settled";

const endedNotice = "Your session has ended. Sign in again to carry on where you were.";
/** The app's routes with a plain page in place of the dealer list, which would ask the API for dealers. */
const table = () => withRouteElement(routes, "/dealers", <h1>Test dealers page</h1>);

async function signInWithPassword(user: ReturnType<typeof userEvent.setup>) {
  await user.type(await screen.findByLabelText(/^Email address/), fakeEmail.staff);
  await user.type(screen.getByLabelText(/^Password/), fakePassword);
  await user.click(screen.getByRole("button", { name: "Sign in" }));
  await screen.findByText(fakeAuthenticatorUri);
}

function ReasonReadout() {
  const { state, signedOutReason } = useAuth();
  return <p data-testid="auth-reason">{`${state}:${signedOutReason ?? ""}`}</p>;
}

describe("EnrollAuthenticatorPage", () => {
  it("Enrolment_is_forced_when_required_and_shows_recovery_codes_once", async () => {
    const fake = fakeAccountServer({ kind: "staff", enrolled: false });
    server.use(...fake.handlers);
    const app = renderApp("/sign-in");
    const user = userEvent.setup();

    await user.type(await screen.findByLabelText(/^Email address/), fakeEmail.staff);
    await user.type(screen.getByLabelText(/^Password/), fakePassword);
    await user.click(screen.getByRole("button", { name: "Sign in" }));

    // Forced: the person lands on enrolment, not on the dealer list.
    expect(await screen.findByRole("heading", { level: 1, name: "Set up your authenticator app" })).toHaveFocus();
    expect(app.location()).toBe("/account/authenticator");

    // The key in groups, the link as text and a QR code drawn here (an SVG with a name, no image fetched).
    expect(await screen.findByText("TEST KEYT ESTK EYTE STKE Y234")).toBeInTheDocument();
    expect(screen.getByText(fakeAuthenticatorUri)).toBeInTheDocument();
    const qr = screen.getByRole("img", { name: /QR code/ });
    expect(qr.tagName.toLowerCase()).toBe("svg");
    expect(qr.querySelector("path")?.getAttribute("d")).toMatch(/^M\d/);
    expect(document.querySelector("img")).toBeNull();
    expect(screen.getByText(/type the key into the app instead/i)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    // Copy puts the key without spaces on the clipboard.
    await user.click(screen.getByRole("button", { name: "Copy key" }));
    expect(await navigator.clipboard.readText()).toBe(fakeSharedKey);

    // A wrong code is refused on the page.
    await user.type(screen.getByLabelText(/^Code/), "000000");
    await user.click(screen.getByRole("button", { name: "Check code" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("That code is not right.");

    await user.clear(screen.getByLabelText(/^Code/));
    await user.type(screen.getByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Check code" }));

    // Recovery codes, once, with the setup key gone from the page.
    expect(await screen.findByRole("heading", { level: 1, name: "Save your recovery codes" })).toHaveFocus();
    const list = screen.getByRole("list", { name: "Recovery codes" });
    expect(within(list).getAllByRole("listitem").map((item) => item.textContent)).toEqual(fakeRecoveryCodes);
    expect(screen.queryByText(fakeAuthenticatorUri)).not.toBeInTheDocument();
    // Leaving or reloading the page loses the codes, and the page says so.
    expect(screen.getByText(/If you leave or reload this page before saving them, they are lost\./)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    await user.click(screen.getByRole("button", { name: "Copy codes" }));
    expect(await navigator.clipboard.readText()).toBe(fakeRecoveryCodes.join("\n"));

    // The confirmation is required before going on.
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(await screen.findByText("Tick the box to confirm you have saved the codes.")).toBeInTheDocument();
    expect(app.location()).toBe("/account/authenticator");

    await user.click(screen.getByRole("checkbox", { name: /I have saved these/ }));
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
    expect(screen.queryByText(fakeRecoveryCodes[0] ?? "")).not.toBeInTheDocument();

    // Nothing secret was kept in the query or mutation cache (the next test covers the refused second enrolment).
    expect(app.queryClient.getQueryCache().getAll().some((q) => JSON.stringify(q.state.data ?? null).includes(fakeSharedKey))).toBe(false);
    expect(app.queryClient.getMutationCache().getAll()).toHaveLength(0);
  });

  it("an enrolled account is told it already has an authenticator", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    renderApp("/account/authenticator");
    expect(await screen.findByRole("alert")).toHaveTextContent("This account already has an authenticator app set up.");
    // The role check has answered: the link leads to this account's start page.
    expect(await screen.findByRole("link", { name: "Continue" })).toHaveAttribute("href", "/dealers");
  });

  it("the recovery codes stay until confirmed, although the role check has already found a full session", async () => {
    const fake = fakeAccountServer({ kind: "staff", enrolled: false });
    server.use(...fake.handlers);
    const app = renderApp("/sign-in", <ReasonReadout />, { routes: table() });
    const user = userEvent.setup();
    await signInWithPassword(user);
    expect(screen.getByTestId("auth-reason")).toHaveTextContent("signedOut:enrollmentRequired");

    await user.type(screen.getByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Check code" }));

    // The app learns at once that the session is a full one...
    await waitFor(() => {
      expect(screen.getByTestId("auth-reason")).toHaveTextContent("staff:");
    });
    await appSettled();
    // ...and the codes are still there, on the same page, with nothing moved on.
    expect(app.location()).toBe("/account/authenticator");
    const codes = within(screen.getByRole("list", { name: "Recovery codes" })).getAllByRole("listitem");
    expect(codes.map((code) => code.textContent)).toEqual(fakeRecoveryCodes);
    // Continue still needs the confirmation.
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(await screen.findByText("Tick the box to confirm you have saved the codes.")).toBeInTheDocument();
    expect(app.location()).toBe("/account/authenticator");
    await user.click(screen.getByRole("checkbox", { name: "I have saved these" }));
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(await screen.findByRole("heading", { name: "Test dealers page" })).toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
  });

  it("Back at the recovery codes, before the role check has answered, still leads to the start page with no loop", async () => {
    const fake = fakeAccountServer({ kind: "staff", enrolled: false });
    server.use(...fake.handlers);
    const app = renderApp("/sign-in", <><ReasonReadout /><BackButton /></>, { routes: table() });
    const user = userEvent.setup();
    await signInWithPassword(user);
    // The role check that follows the code is held, so the app still believes the session is the restricted one.
    let release = () => {};
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    server.use(
      http.get(
        "/ops/me",
        async () => {
          await gate;
        },
        { once: true },
      ),
    );
    await user.type(screen.getByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Check code" }));
    expect(await screen.findByText(fakeRecoveryCodes[0] ?? "")).toBeInTheDocument();
    expect(screen.getByTestId("auth-reason")).toHaveTextContent("signedOut:enrollmentRequired");

    // Back: the sign-in page sends a restricted session to enrolment again, which finds the account already set up.
    await user.click(screen.getByRole("button", { name: "Test back" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("This account already has an authenticator app set up.");
    // That page checks who is signed in, so its way on leads somewhere.
    await user.click(await screen.findByRole("link", { name: "Continue" }));

    expect(await screen.findByRole("heading", { name: "Test dealers page" })).toBeInTheDocument();
    release();
    await appSettled();
    expect(app.location()).toBe("/dealers");
    expect(screen.getByTestId("auth-reason")).toHaveTextContent("staff:");
    // No loop: sign-in, enrolment, (back to) sign-in, enrolment, dealers; and a handful of requests.
    expect(app.locations).toEqual(["/sign-in", "/account/authenticator", "/sign-in", "/account/authenticator", "/dealers"]);
    expect(fake.requests.filter((r) => r.path === "/api/account/authenticator")).toHaveLength(2);
    expect(fake.requests.filter((r) => r.path === "/ops/me").length).toBeLessThanOrEqual(4);
  });

  it("Back at the recovery codes after the role check has answered goes straight to the start page", async () => {
    const fake = fakeAccountServer({ kind: "staff", enrolled: false });
    server.use(...fake.handlers);
    const app = renderApp("/sign-in", <><ReasonReadout /><BackButton /></>, { routes: table() });
    const user = userEvent.setup();
    await signInWithPassword(user);
    await user.type(screen.getByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Check code" }));
    await waitFor(() => {
      expect(screen.getByTestId("auth-reason")).toHaveTextContent("staff:");
    });

    await user.click(screen.getByRole("button", { name: "Test back" }));

    expect(await screen.findByRole("heading", { name: "Test dealers page" })).toBeInTheDocument();
    await appSettled();
    expect(app.locations).toEqual(["/sign-in", "/account/authenticator", "/sign-in", "/dealers"]);
    expect(fake.requests.filter((r) => r.path === "/api/account/authenticator")).toHaveLength(1);
  });

  it("a session that is still restricted cannot reach a guarded page", async () => {
    const fake = fakeAccountServer({ kind: "staff", enrolled: false, session: "restricted" });
    server.use(...fake.handlers);
    const app = renderApp("/dealers", <ReasonReadout />, { routes: table() });

    expect(await screen.findByText(fakeAuthenticatorUri)).toBeInTheDocument();
    await appSettled();
    expect(app.location()).toBe("/account/authenticator");
    expect(screen.getByTestId("auth-reason")).toHaveTextContent("signedOut:enrollmentRequired");
    expect(screen.queryByRole("heading", { name: "Test dealers page" })).not.toBeInTheDocument();
    expect(app.locations.length).toBeLessThanOrEqual(3);
  });

  it("a session the role check still refuses, on an account already set up, is offered a way out instead of a loop", async () => {
    // Should not happen, but the server's two answers are separate: restricted for the role check, set up for the setup key.
    const fake = fakeAccountServer({ kind: "staff", enrolled: true, session: "restricted" });
    server.use(...fake.handlers);
    const app = renderApp("/account/authenticator", <ReasonReadout />, { routes: table() });

    expect(await screen.findByRole("alert")).toHaveTextContent("This account already has an authenticator app set up.");
    const out = await screen.findByRole("button", { name: "Sign out and sign in again" });
    expect(screen.queryByRole("link", { name: "Continue" })).not.toBeInTheDocument();
    await appSettled();
    expect(app.locations).toEqual(["/account/authenticator"]);
    expect(fake.requests.filter((r) => r.path === "/api/account/authenticator")).toHaveLength(1);

    await userEvent.setup().click(out);
    expect(await screen.findByLabelText(/^Email address/)).toBeInTheDocument();
    expect(app.location()).toBe("/sign-in");
  });

  it("An_authenticator_set_up_elsewhere_meanwhile_shows_the_already_set_up_state", async () => {
    // Final review F-m1: the code is refused as already set up; the page shows that state and its way on, not a dead form.
    const fake = fakeAccountServer({ kind: "staff", enrolled: false, session: "restricted" });
    server.use(...fake.handlers);
    renderApp("/account/authenticator", undefined, { routes: table() });
    await screen.findByText(fakeAuthenticatorUri);
    fake.state.enrolled = true;
    const user = userEvent.setup();
    await user.type(screen.getByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Check code" }));
    expect(await screen.findByRole("button", { name: "Sign out and sign in again" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Check code" })).not.toBeInTheDocument();
    expect(screen.getByRole("alert")).toHaveTextContent("This account already has an authenticator app set up.");
  });

  it("Continue_after_the_codes_does_not_sign_out_a_signed_in_person_on_a_passing_server_error", async () => {
    // Final review F-m2: the app already knows the session is full; Continue does not ask again.
    const fake = fakeAccountServer({ kind: "staff", enrolled: false });
    server.use(...fake.handlers);
    const app = renderApp("/sign-in", <ReasonReadout />, { routes: table() });
    const user = userEvent.setup();
    await signInWithPassword(user);
    await user.type(screen.getByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Check code" }));
    await waitFor(() => {
      expect(screen.getByTestId("auth-reason")).toHaveTextContent("staff:");
    });
    server.use(http.get("/ops/me", () => problemResponse(503, "unavailable", "The service is unavailable.")));
    await user.click(screen.getByRole("checkbox", { name: "I have saved these" }));
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(await screen.findByRole("heading", { name: "Test dealers page" })).toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
  });

  it("a refused account is told so, with sign out and no retry", async () => {
    server.use(
      http.get("/api/account/authenticator", () => problemResponse(403, "tenant-access-denied", "Access denied.")),
      ...fakeAccountServer({ kind: "dealerUser", enrolled: false, session: "restricted" }).handlers,
    );
    const app = renderApp("/account/authenticator");
    expect(await screen.findByRole("alert")).toHaveTextContent("This account cannot use DealerDynamo right now.");
    expect(screen.queryByRole("button", { name: "Try again" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await userEvent.setup().click(screen.getByRole("button", { name: "Sign out" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    expect(app.location()).toBe("/sign-in");
  });

  it("a server error offers to try again", async () => {
    server.use(
      http.get("/api/account/authenticator", () => problemResponse(500, "server-error", "An unexpected error occurred.")),
      ...fakeAccountServer({ kind: "staff", enrolled: false, session: "restricted" }).handlers,
    );
    renderApp("/account/authenticator");
    expect(await screen.findByRole("button", { name: "Try again" })).toBeInTheDocument();
  });

  it("a restricted session that ends before the setup key arrives goes to sign-in once, with no loop", async () => {
    const fake = fakeAccountServer({ kind: "staff", enrolled: false, session: "restricted" });
    let releaseKey = () => {};
    const keyGate = new Promise<void>((resolve) => {
      releaseKey = resolve;
    });
    server.use(
      // Holds the first setup-key request until the role check has answered "restricted"; then falls through to the fake.
      http.get("/api/account/authenticator", async () => {
        await keyGate;
      }),
      ...fake.handlers,
    );
    const app = renderApp("/account/authenticator", <ReasonReadout />);
    await waitFor(() => {
      expect(screen.getByTestId("auth-reason")).toHaveTextContent("signedOut:enrollmentRequired");
    });

    // The session ends (it expired, or was signed out in another tab).
    fake.state.session = "none";
    releaseKey();

    expect(await screen.findByLabelText(/^Email address/)).toBeInTheDocument();
    await appSettled();
    expect(app.location()).toBe("/sign-in");
    // The sign-in page says why the person is there.
    expect(screen.getByText(endedNotice)).toBeInTheDocument();
    expect(screen.getByTestId("auth-reason")).toHaveTextContent("signedOut:");
    expect(screen.getByTestId("auth-reason")).not.toHaveTextContent("enrollmentRequired");
    expect(fake.requests.filter((r) => r.path === "/api/account/authenticator")).toHaveLength(1);

    // Signing in again works and leads back to enrolment.
    const user = userEvent.setup();
    await user.type(screen.getByLabelText(/^Email address/), fakeEmail.staff);
    await user.type(screen.getByLabelText(/^Password/), fakePassword);
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    expect(await screen.findByText(fakeAuthenticatorUri)).toBeInTheDocument();
    expect(app.location()).toBe("/account/authenticator");
  });

  it("a restricted session that ends before the code is checked goes to sign-in once, with no loop", async () => {
    const fake = fakeAccountServer({ kind: "staff", enrolled: false, session: "restricted" });
    server.use(...fake.handlers);
    const app = renderApp("/account/authenticator", <ReasonReadout />);
    await screen.findByText(fakeAuthenticatorUri);
    await waitFor(() => {
      expect(screen.getByTestId("auth-reason")).toHaveTextContent("signedOut:enrollmentRequired");
    });

    fake.state.session = "none";
    const user = userEvent.setup();
    await user.type(screen.getByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Check code" }));

    expect(await screen.findByLabelText(/^Email address/)).toBeInTheDocument();
    await appSettled();
    expect(app.location()).toBe("/sign-in");
    expect(screen.getByText(endedNotice)).toBeInTheDocument();
    expect(screen.getByTestId("auth-reason")).not.toHaveTextContent("enrollmentRequired");
    expect(fake.requests.filter((r) => r.path === "/api/account/authenticator/verify")).toHaveLength(1);
    expect(fake.requests.filter((r) => r.path === "/api/account/authenticator")).toHaveLength(1);

    await user.type(screen.getByLabelText(/^Email address/), fakeEmail.staff);
    await user.type(screen.getByLabelText(/^Password/), fakePassword);
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    expect(await screen.findByText(fakeAuthenticatorUri)).toBeInTheDocument();
  });

  it("a visit without a session goes to sign-in", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    const app = renderApp("/account/authenticator");
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });
    // Nobody was signed in: no session ended.
    expect(screen.queryByText(endedNotice)).not.toBeInTheDocument();
  });

  it("leaving the page drops the setup key from the query cache", async () => {
    server.use(...fakeAccountServer({ kind: "staff", enrolled: false, session: "restricted" }).handlers);
    const app = renderApp("/account/authenticator");
    await screen.findByText(fakeAuthenticatorUri);
    app.unmount();
    await waitFor(() => {
      expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
    });
  });
});
