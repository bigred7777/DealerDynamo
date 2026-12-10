import { render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { fakeAccountServer } from "../test/fakeAccount";
import { server } from "../test/server";
import { App } from "./App";

describe("App", () => {
  it("sends a signed-out visitor from the start page to sign-in", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    window.history.replaceState(null, "", "/");
    render(<App />);
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    await waitFor(() => {
      expect(window.location.pathname).toBe("/sign-in");
    });
    window.history.replaceState(null, "", "/");
  });
});
