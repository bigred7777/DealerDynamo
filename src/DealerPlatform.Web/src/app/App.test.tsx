import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { App } from "./App";

describe("App", () => {
  it("renders_the_app_shell_placeholder", () => {
    render(<App />);
    expect(screen.getByRole("heading", { level: 1, name: "DealerDynamo" })).toBeInTheDocument();
  });
});
