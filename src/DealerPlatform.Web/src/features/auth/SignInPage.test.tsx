import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { fakeAccountServer, fakeEmail, fakePassword, fakeTotp } from "../../test/fakeAccount";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { server } from "../../test/server";
import { http } from "msw";
import { startSecondStep } from "./signInFlow";

const genericMessage = "That email or password is not right, or the account is locked.";

async function signIn(email: string, password: string) {
  const user = userEvent.setup();
  await user.type(await screen.findByLabelText(/^Email address/), email);
  await user.type(screen.getByLabelText(/^Password/), password);
  await user.click(screen.getByRole("button", { name: "Sign in" }));
  return user;
}

describe("SignInPage", () => {
  it("Staff_sign_in_lands_on_the_dealer_list", async () => {
    const fake = fakeAccountServer({ kind: "staff" });
    server.use(...fake.handlers);
    const app = renderApp("/sign-in");

    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    await waitFor(() => {
      expect(document.title).toBe("Sign in · DealerDynamo");
    });
    // A fresh load leaves focus alone (at the top of the document); every later step moves it to the heading.
    expect(document.body).toHaveFocus();
    const user = await signIn(fakeEmail.staff, fakePassword);

    expect(await screen.findByRole("heading", { level: 1, name: "Enter your sign-in code" })).toHaveFocus();
    expect(app.location()).toBe("/sign-in/two-factor");
    await user.type(screen.getByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Continue" }));

    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
    // The password went to the API once and nowhere else.
    expect(fake.requests.filter((r) => r.path === "/api/account/login")).toHaveLength(1);
    expect(fake.requests.find((r) => r.path === "/api/account/login/2fa")?.body).toEqual({ code: fakeTotp, rememberMachine: false });
  });

  it("Dealer_user_sign_in_lands_on_the_placeholder", async () => {
    const fake = fakeAccountServer({ kind: "dealerUser" });
    server.use(...fake.handlers);
    const app = renderApp("/sign-in");

    const user = await signIn(fakeEmail.dealerUser, fakePassword);
    await user.type(await screen.findByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Continue" }));

    expect(await screen.findByRole("heading", { level: 1, name: "Your DealerDynamo workspace is being set up" })).toBeInTheDocument();
    expect(app.location()).toBe("/welcome");
  });

  it("Wrong_password_shows_the_generic_message", async () => {
    const fake = fakeAccountServer({ kind: "staff" });
    server.use(...fake.handlers);
    const app = renderApp("/sign-in");

    await signIn(fakeEmail.staff, "test-wrong-password");
    expect(await screen.findByRole("alert")).toHaveTextContent(genericMessage);
    expect(app.location()).toBe("/sign-in");
    // The password field is emptied; the address is kept.
    expect(screen.getByLabelText(/^Password/)).toHaveValue("");
    expect(screen.getByLabelText(/^Email address/)).toHaveValue(fakeEmail.staff);
    expect(await axe(document.body)).toHaveNoViolations();

    // An unknown address (the server answers it like a wrong password) gets exactly the same words.
    const user = userEvent.setup();
    await user.clear(screen.getByLabelText(/^Email address/));
    await user.type(screen.getByLabelText(/^Email address/), "nobody@example.com");
    await user.type(screen.getByLabelText(/^Password/), fakePassword);
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "/api/account/login")).toHaveLength(2);
    });
    expect(await screen.findByRole("alert")).toHaveTextContent(genericMessage);

    // So does a locked account (423).
    fake.state.locked = true;
    await user.clear(screen.getByLabelText(/^Email address/));
    await user.type(screen.getByLabelText(/^Email address/), fakeEmail.staff);
    await user.type(screen.getByLabelText(/^Password/), fakePassword);
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "/api/account/login")).toHaveLength(3);
    });
    expect(await screen.findByRole("alert")).toHaveTextContent(genericMessage);
    expect(screen.getByRole("alert")).not.toHaveTextContent(/locked for|password is wrong|email is wrong/i);
  });

  it("asks for both fields before sending anything, with messages under the fields", async () => {
    const fake = fakeAccountServer({ kind: "staff" });
    server.use(...fake.handlers);
    renderApp("/sign-in");

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Sign in" }));

    expect(await screen.findByText("Enter your email address.")).toBeInTheDocument();
    expect(screen.getByText("Enter your password.")).toBeInTheDocument();
    expect(screen.getByLabelText(/^Email address/)).toHaveAttribute("aria-invalid", "true");
    expect(fake.requests.some((r) => r.path === "/api/account/login")).toBe(false);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("uses the autocomplete hints password managers need and allows paste", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    renderApp("/sign-in");

    const email = await screen.findByLabelText(/^Email address/);
    const password = screen.getByLabelText(/^Password/);
    expect(email).toHaveAttribute("autocomplete", "username");
    expect(email).toHaveAttribute("type", "email");
    expect(password).toHaveAttribute("autocomplete", "current-password");
    expect(password).toHaveAttribute("type", "password");
    expect(email.closest("form")).toHaveAttribute("novalidate");

    const user = userEvent.setup();
    await user.click(password);
    await user.paste(fakePassword);
    expect(password).toHaveValue(fakePassword);
  });

  it("goes straight to enrolment when the account has no authenticator yet", async () => {
    server.use(...fakeAccountServer({ kind: "staff", enrolled: false }).handlers);
    const app = renderApp("/sign-in");

    await signIn(fakeEmail.staff, fakePassword);
    expect(await screen.findByRole("heading", { level: 1, name: "Set up your authenticator app" })).toHaveFocus();
    expect(app.location()).toBe("/account/authenticator");
  });

  it("says when there have been too many attempts", async () => {
    server.use(
      http.post("/api/account/login", () => problemResponse(429, "rate-limited", "Too many attempts. Try again later.")),
      ...fakeAccountServer({ kind: "staff" }).handlers,
    );
    renderApp("/sign-in");

    await signIn(fakeEmail.staff, fakePassword);
    expect(await screen.findByRole("alert")).toHaveTextContent("There have been too many sign-in attempts. Wait a few minutes, then try again.");
  });

  it("sends a signed-in person on to their start page", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    const app = renderApp("/sign-in");

    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
  });

  it.each(["/sign-in", "/sign-in/two-factor", "/sign-in/recovery"])(
    "a session waiting for enrolment that opens %s goes to enrolment",
    async (route) => {
      server.use(...fakeAccountServer({ kind: "staff", enrolled: false, session: "restricted" }).handlers);
      startSecondStep();
      const app = renderApp(route);
      expect(await screen.findByRole("heading", { level: 1, name: "Set up your authenticator app" })).toBeInTheDocument();
      expect(app.location()).toBe("/account/authenticator");
      expect(screen.queryByLabelText(/^Password/)).not.toBeInTheDocument();
    },
  );

  it("never logs or stores the password or code", async () => {
    const spies = (["log", "info", "warn", "error", "debug"] as const).map((method) => vi.spyOn(console, method));
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    renderApp("/sign-in");

    const user = await signIn(fakeEmail.staff, fakePassword);
    await user.type(await screen.findByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Continue" }));
    await screen.findByRole("heading", { level: 1, name: "Dealers" });

    const logged = spies.flatMap((spy) => spy.mock.calls.flat().map((arg) => String(arg))).join("\n");
    expect(logged).not.toContain(fakePassword);
    expect(logged).not.toContain(fakeTotp);
    expect(localStorage.length).toBe(0);
    expect(sessionStorage.length).toBe(0);
    for (const spy of spies) spy.mockRestore();
  });
});
