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
import { renderApp } from "../../test/renderApp";
import { server } from "../../test/server";

function ReasonReadout() {
  const { state, signedOutReason } = useAuth();
  return <p data-testid="auth-reason">{`${state}:${signedOutReason ?? ""}`}</p>;
}

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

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
    expect(screen.getByRole("link", { name: "Continue" })).toHaveAttribute("href", "/");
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
    await sleep(200);
    expect(app.location()).toBe("/sign-in");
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
    await sleep(200);
    expect(app.location()).toBe("/sign-in");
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
