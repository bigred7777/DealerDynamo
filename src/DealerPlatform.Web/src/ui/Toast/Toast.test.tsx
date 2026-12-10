import { act, render, screen, within } from "@testing-library/react";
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

/** The visible toast list. The live region holds a second, visually hidden copy of each message for screen readers. */
function visible() {
  return within(screen.getByRole("region", { name: "Notifications" }));
}

describe("Toast", () => {
  beforeEach(() => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it("announces messages through one polite, non-atomic live region that exists before the first toast and holds no buttons", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    const regions = screen.getAllByRole("status");
    expect(regions).toHaveLength(1);
    const live = regions[0] as HTMLElement;
    expect(live).toHaveAttribute("aria-live", "polite");
    expect(live).toHaveAttribute("aria-atomic", "false");
    expect(live).toBeEmptyDOMElement();

    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(live).toHaveTextContent("Limit saved.");
    const first = live.firstElementChild;
    expect(first).not.toBeNull();

    // A second toast adds one message node; the first is neither re-created nor re-read.
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(live.children).toHaveLength(2);
    expect(live.firstElementChild).toBe(first);
    expect(first?.isConnected).toBe(true);
    expect(within(live).queryByRole("button")).not.toBeInTheDocument();
    expect(screen.getAllByRole("status")).toHaveLength(1);
  });

  it("has no Notifications region while there are no toasts", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(screen.getByRole("region", { name: "Notifications" })).toBeInTheDocument();
    await user.click(visible().getByRole("button", { name: "Close" }));
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
  });

  it("shows the toasts with their Close buttons in a labelled region outside the live region", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    const region = screen.getByRole("region", { name: "Notifications" });
    expect(region).not.toHaveAttribute("aria-live");
    expect(region.closest("[aria-live]")).toBeNull();
    expect(within(region).getByText("Limit saved.")).toBeInTheDocument();
    expect(within(region).getByRole("button", { name: "Close" })).toBeInTheDocument();
  });

  it("removes the message from the live region when the toast goes", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    await user.click(screen.getByRole("button", { name: "Close" }));
    expect(screen.getByRole("status")).toBeEmptyDOMElement();
  });

  it("returns focus to where it was when a focused toast is closed", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <main>
          <Saver />
        </main>
      </ToastProvider>,
    );
    const save = screen.getByRole("button", { name: "Save" });
    await user.click(save);
    await user.click(save);
    await user.tab();
    const [firstClose] = screen.getAllByRole("button", { name: "Close" });
    expect(firstClose).toHaveFocus();
    await user.keyboard("{Enter}");
    expect(save).toHaveFocus();

    // Escape works the same way.
    await user.tab();
    expect(screen.getByRole("button", { name: "Close" })).toHaveFocus();
    await user.keyboard("{Escape}");
    expect(save).toHaveFocus();
  });

  it("falls back to main when there is nowhere to return focus to", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <main>
          <Saver />
        </main>
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    (document.activeElement as HTMLElement | null)?.blur();
    act(() => {
      screen.getByRole("button", { name: "Close" }).focus();
    });
    await user.keyboard("{Enter}");
    expect(screen.getByRole("main")).toHaveFocus();
  });

  it("dismisses itself after a while", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(visible().getByText("Limit saved.")).toBeInTheDocument();
    act(() => {
      vi.advanceTimersByTime(toastDuration - 100);
    });
    expect(visible().getByText("Limit saved.")).toBeInTheDocument();
    act(() => {
      vi.advanceTimersByTime(200);
    });
    // The last toast has gone, and the region with it.
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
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
    expect(visible().getAllByText("Limit saved.")).toHaveLength(1);

    screen.getByRole("button", { name: "Close" }).focus();
    await user.keyboard("{Escape}");
    // The last toast has gone, and the region with it.
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
  });

  it("does not dismiss itself while the pointer or focus is on it", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    await user.hover(visible().getByText("Limit saved."));
    act(() => {
      vi.advanceTimersByTime(toastDuration * 3);
    });
    expect(visible().getByText("Limit saved.")).toBeInTheDocument();

    act(() => {
      screen.getByRole("button", { name: "Close" }).focus();
    });
    await user.unhover(visible().getByText("Limit saved."));
    act(() => {
      vi.advanceTimersByTime(toastDuration * 3);
    });
    expect(visible().getByText("Limit saved.")).toBeInTheDocument();

    // Once both have left, the timer starts again.
    act(() => {
      screen.getByRole("button", { name: "Close" }).blur();
    });
    act(() => {
      vi.advanceTimersByTime(toastDuration + 100);
    });
    // The last toast has gone, and the region with it.
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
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
