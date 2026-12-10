import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { CharacterCount } from "./CharacterCount";

describe("CharacterCount", () => {
  it("stays quiet far from the limit and counts in words near and over it", () => {
    const { rerender } = render(<CharacterCount value={"x".repeat(10)} max={100} />);
    expect(screen.queryByText(/of 100 characters/)).not.toBeInTheDocument();
    rerender(<CharacterCount value={"x".repeat(51)} max={50} />);
    expect(screen.getByText("51 of 50 characters")).toBeInTheDocument();
    expect(screen.getByText("1 character too many")).toBeInTheDocument();
    rerender(<CharacterCount value={"x".repeat(49)} max={50} />);
    expect(screen.getByText("1 character left")).toBeInTheDocument();
  });
});
