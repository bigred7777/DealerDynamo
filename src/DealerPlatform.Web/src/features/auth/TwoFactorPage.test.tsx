import { screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { fakeAccountServer, fakeEmail, fakePassword, fakeRecoveryCode, fakeTotp } from "../../test/fakeAccount";
import { renderApp } from "../../test/renderApp";
import { server } from "../../test/server";

async function passwordStep() {
  const user = userEvent.setup();
  await user.type(await screen.findByLabelText(/^Email address/), fakeEmail.staff);
  await user.type(screen.getByLabelText(/^Password/), fakePassword);
  await user.click(screen.getByRole("button", { name: "Sign in" }));
  await screen.findByRole("heading", { level: 1, name: "Enter your sign-in code" });
  return user;
}

describe("TwoFactorPage and RecoveryPage", () => {
  it("Two_factor_and_recovery_code_paths", async () => {
    const fake = fakeAccountServer({ kind: "staff" });
    server.use(...fake.handlers);
    const app = renderApp("/sign-in");

    // Authenticator code: a wrong one is refused on the page, with the field kept for a new try.
    const user = await passwordStep();
    const code = screen.getByLabelText(/^Code/);
    expect(code).toHaveAttribute("autocomplete", "one-time-code");
    expect(code).toHaveAttribute("inputmode", "numeric");
    expect(await axe(document.body)).toHaveNoViolations();
    await user.type(code, "000000");
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("That code is not right.");
    expect(app.location()).toBe("/sign-in/two-factor");
    expect(await axe(document.body)).toHaveNoViolations();

    // Switch to a recovery code instead.
    await user.click(screen.getByRole("link", { name: "Use a recovery code instead" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Use a recovery code" })).toHaveFocus();
    expect(app.location()).toBe("/sign-in/recovery");
    expect(await axe(document.body)).toHaveNoViolations();
    await user.type(screen.getByLabelText(/^Recovery code/), "TEST9-WRONG");
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("That recovery code is not right");

    await user.clear(screen.getByLabelText(/^Recovery code/));
    await user.type(screen.getByLabelText(/^Recovery code/), fakeRecoveryCode);
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
    expect(fake.requests.find((r) => r.path === "/api/account/login/recovery" && r.body !== undefined)?.body).toEqual({ code: "TEST9-WRONG" });
  });

  it("checks the code's form before sending it", async () => {
    const fake = fakeAccountServer({ kind: "staff" });
    server.use(...fake.handlers);
    renderApp("/sign-in");

    const user = await passwordStep();
    await user.type(screen.getByLabelText(/^Code/), "12a");
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(await screen.findByText("Enter the 6-digit code from your authenticator app.")).toBeInTheDocument();
    expect(fake.requests.some((r) => r.path === "/api/account/login/2fa")).toBe(false);

    // Spaces as the app shows them are fine.
    await user.clear(screen.getByLabelText(/^Code/));
    await user.type(screen.getByLabelText(/^Code/), "123 456");
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
  });

  it("a direct visit to either second step goes back to sign-in", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    const app = renderApp("/sign-in/two-factor");
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    expect(app.location()).toBe("/sign-in");
    app.unmount();

    const recovery = renderApp("/sign-in/recovery");
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    expect(recovery.location()).toBe("/sign-in");
  });

  it("a second step that timed out on the server starts again", async () => {
    const fake = fakeAccountServer({ kind: "staff" });
    server.use(...fake.handlers);
    renderApp("/sign-in");

    const user = await passwordStep();
    fake.state.session = "none";
    await user.type(screen.getByLabelText(/^Code/), fakeTotp);
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Your sign-in took too long.");
    await user.click(screen.getByRole("link", { name: "Start again" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
  });
});
