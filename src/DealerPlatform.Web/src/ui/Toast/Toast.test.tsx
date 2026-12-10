import { act, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderWithProviders } from "../../test/render";
import { Button } from "../Button/Button";
import { ToastProvider, toastDuration } from "./Toast";
import { useToast } from "./useToast";

function Saver({ message = "Limit saved.", tone }: { message?: string; tone?: "good" | "bad" }) {
  const toast = useToast();
  return (
    <Button
      variant="primary"
      onClick={() => {
        toast.show(message, tone === undefined ? undefined : { tone });
      }}
    >
      Save
    </Button>
  );
}

describe("Toast", () => {
  beforeEach(() => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it("shows messages in one polite live region that exists before the first toast", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    const regions = screen.getAllByRole("status");
    expect(regions).toHaveLength(1);
    const region = regions[0] as HTMLElement;
    expect(region).toHaveAttribute("aria-live", "polite");
    expect(region).toHaveAccessibleName("Notifications");

    await user.click(screen.getByRole("button", { name: "Save" }));
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(region).toHaveTextContent("Limit saved.");
    expect(screen.getAllByText("Limit saved.")).toHaveLength(2);
    expect(screen.getAllByRole("status")).toHaveLength(1);
  });

  it("dismisses itself after a while", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(screen.getByText("Limit saved.")).toBeInTheDocument();
    act(() => {
      vi.advanceTimersByTime(toastDuration - 100);
    });
    expect(screen.getByText("Limit saved.")).toBeInTheDocument();
    act(() => {
      vi.advanceTimersByTime(200);
    });
    expect(screen.queryByText("Limit saved.")).not.toBeInTheDocument();
  });

  it("can be dismissed by keyboard, with its Close button or Escape", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    await user.click(screen.getByRole("button", { name: "Save" }));
    const closes = screen.getAllByRole("button", { name: "Close" });
    expect(closes).toHaveLength(2);
    expect(closes[0]).toHaveAccessibleDescription("Limit saved.");

    (closes[0] as HTMLElement).focus();
    await user.keyboard("{Enter}");
    expect(screen.getAllByText("Limit saved.")).toHaveLength(1);

    screen.getByRole("button", { name: "Close" }).focus();
    await user.keyboard("{Escape}");
    expect(screen.queryByText("Limit saved.")).not.toBeInTheDocument();
  });

  it("does not dismiss itself while the pointer or focus is on it", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    await user.hover(screen.getByText("Limit saved."));
    act(() => {
      vi.advanceTimersByTime(toastDuration * 3);
    });
    expect(screen.getByText("Limit saved.")).toBeInTheDocument();

    act(() => {
      screen.getByRole("button", { name: "Close" }).focus();
    });
    await user.unhover(screen.getByText("Limit saved."));
    act(() => {
      vi.advanceTimersByTime(toastDuration * 3);
    });
    expect(screen.getByText("Limit saved.")).toBeInTheDocument();

    // Once both have left, the timer starts again.
    act(() => {
      screen.getByRole("button", { name: "Close" }).blur();
    });
    act(() => {
      vi.advanceTimersByTime(toastDuration + 100);
    });
    expect(screen.queryByText("Limit saved.")).not.toBeInTheDocument();
  });

  it("marks the tone in words as well as colour", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver message="The limit was not saved." tone="bad" />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(screen.getByRole("status")).toHaveTextContent("Problem: The limit was not saved.");
  });

  it("is available from renderWithProviders", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    renderWithProviders(<Saver />);
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(screen.getByRole("status")).toHaveTextContent("Limit saved.");
  });

  it("throws a clear error when used outside the provider", () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    expect(() => render(<Saver />)).toThrow(/ToastProvider/);
  });

  it("has no axe violations with toasts showing", async () => {
    vi.useRealTimers();
    const user = userEvent.setup();
    const { container } = render(
      <ToastProvider>
        <main>
          <Saver />
        </main>
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(await axe(container)).toHaveNoViolations();
  });
});
