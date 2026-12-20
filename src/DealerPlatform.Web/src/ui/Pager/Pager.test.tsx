import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Pager, type PagerProps } from "./Pager";

const base: PagerProps = { page: 2, pageSize: 25, total: 112, onPage: () => undefined, label: "Lead pages" };
const previous = () => screen.getByRole("button", { name: "Previous" });
const next = () => screen.getByRole("button", { name: "Next" });

/** A list that moves to the asked page at once, as a caller does when the answer arrives. */
function Paged({ start, total = 112 }: { start: number; total?: number }) {
  const [page, setPage] = useState(start);
  return <Pager page={page} pageSize={25} total={total} onPage={setPage} label="Lead pages" />;
}

describe("Pager", () => {
  it("Renders_nothing_for_one_page_or_none", () => {
    const { container, rerender } = render(<Pager {...base} page={1} total={25} />);
    expect(container).toBeEmptyDOMElement();
    rerender(<Pager {...base} page={1} total={0} />);
    expect(container).toBeEmptyDOMElement();
    rerender(<Pager {...base} page={1} total={26} />);
    expect(screen.getByRole("navigation", { name: "Lead pages" })).toBeInTheDocument();
  });

  it("Is_a_navigation_named_by_its_label_with_the_range_as_a_status", () => {
    render(<Pager {...base} />);
    const nav = screen.getByRole("navigation", { name: "Lead pages" });
    expect(nav).toContainElement(screen.getByRole("status"));
    expect(screen.getByRole("status")).toHaveTextContent("Showing 26 to 50 of 112");
  });

  it("Shows_the_last_range_on_the_last_page", () => {
    render(<Pager {...base} page={5} />);
    expect(screen.getByRole("status")).toHaveTextContent("Showing 101 to 112 of 112");
  });

  it("Next_and_Previous_ask_for_the_page_after_and_before", async () => {
    const user = userEvent.setup();
    const onPage = vi.fn();
    render(<Pager {...base} page={3} onPage={onPage} />);
    await user.tab();
    expect(previous()).toHaveFocus();
    await user.keyboard("{Enter}");
    expect(onPage).toHaveBeenLastCalledWith(2);
    await user.tab();
    expect(next()).toHaveFocus();
    await user.keyboard(" ");
    expect(onPage).toHaveBeenLastCalledWith(4);
    await user.click(next());
    expect(onPage).toHaveBeenCalledTimes(3);
  });

  it("Disables_Previous_on_the_first_page_and_Next_on_the_last", () => {
    const { rerender } = render(<Pager {...base} page={1} />);
    expect(previous()).toBeDisabled();
    expect(next()).toBeEnabled();
    rerender(<Pager {...base} page={5} />);
    expect(previous()).toBeEnabled();
    expect(next()).toBeDisabled();
  });

  it("Hands_focus_to_the_other_button_when_the_pressed_one_is_disabled_at_an_end", async () => {
    const user = userEvent.setup();
    render(<Paged start={4} />);
    await user.click(next());
    expect(screen.getByRole("status")).toHaveTextContent("Showing 101 to 112 of 112");
    expect(next()).toBeDisabled();
    expect(previous()).toHaveFocus();
    // Back down to the first page by keyboard: focus ends on Next.
    for (let page = 5; page > 1; page -= 1) await user.keyboard("{Enter}");
    expect(screen.getByRole("status")).toHaveTextContent("Showing 1 to 25 of 112");
    expect(previous()).toBeDisabled();
    expect(next()).toHaveFocus();
  });

  it("Keeps_focus_on_the_pressed_button_in_the_middle", async () => {
    const user = userEvent.setup();
    render(<Paged start={2} />);
    await user.click(next());
    expect(screen.getByRole("status")).toHaveTextContent("Showing 51 to 75 of 112");
    expect(next()).toHaveFocus();
  });

  it("Drops_a_pending_hand_off_when_the_page_arrives_not_at_an_end", async () => {
    const user = userEvent.setup();
    const onPage = vi.fn();
    const list = (page: number, total: number) => (
      <>
        <input aria-label="Test filter" />
        <Pager {...base} page={page} total={total} onPage={onPage} />
      </>
    );
    const { rerender } = render(list(4, 112));
    // Next on page 4 of 5; rows arrive meanwhile, so page 5 is not the last page after all.
    await user.click(next());
    rerender(list(5, 130));
    const filter = screen.getByRole("textbox", { name: "Test filter" });
    await user.click(filter);
    // Later a re-read removes rows and page 5 becomes the last page: focus stays where the person is.
    rerender(list(5, 112));
    expect(filter).toHaveFocus();
  });

  it("Moves_focus_to_the_given_place_when_it_goes_while_holding_focus", async () => {
    const user = userEvent.setup();
    const list = (total: number) => (
      <main>
        <h2 tabIndex={-1}>Test list</h2>
        <Pager {...base} total={total} focusWhenGone={() => screen.getByRole("heading", { name: "Test list" })} />
      </main>
    );
    const { rerender } = render(list(112));
    await user.click(next());
    expect(next()).toHaveFocus();
    rerender(list(25));
    expect(screen.queryByRole("navigation")).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Test list" })).toHaveFocus();
  });

  it("Moves_focus_to_main_when_it_goes_while_holding_focus_and_no_place_is_given", async () => {
    const user = userEvent.setup();
    const { rerender, unmount } = render(
      <main>
        <Pager {...base} />
      </main>,
    );
    await user.click(previous());
    rerender(<main>{null}</main>);
    expect(screen.getByRole("main")).toHaveFocus();
    unmount();
  });

  it("Leaves_focus_alone_when_it_goes_while_focus_is_elsewhere", async () => {
    const user = userEvent.setup();
    const list = (total: number) => (
      <main>
        <input aria-label="Test filter" />
        <Pager {...base} total={total} />
      </main>
    );
    const { rerender } = render(list(112));
    await user.click(next());
    await user.click(screen.getByRole("textbox", { name: "Test filter" }));
    rerender(list(25));
    expect(screen.getByRole("textbox", { name: "Test filter" })).toHaveFocus();
  });

  it("Changes_the_status_words_in_the_same_region", () => {
    const { rerender } = render(<Pager {...base} />);
    const status = screen.getByRole("status");
    rerender(<Pager {...base} page={3} />);
    expect(screen.getByRole("status")).toBe(status);
    expect(status).toHaveTextContent("Showing 51 to 75 of 112");
  });

  it("Busy_keeps_focus_and_ignores_presses", async () => {
    const user = userEvent.setup();
    const onPage = vi.fn();
    render(<Pager {...base} onPage={onPage} busy />);
    expect(previous()).toHaveAttribute("aria-disabled", "true");
    expect(next()).toHaveAttribute("aria-disabled", "true");
    await user.tab();
    await user.tab();
    expect(next()).toHaveFocus();
    await user.keyboard("{Enter}");
    await user.click(previous());
    expect(onPage).not.toHaveBeenCalled();
  });

  it("A_page_past_the_end_shows_the_last_range_and_steps_back_inside", async () => {
    const user = userEvent.setup();
    const onPage = vi.fn();
    render(<Pager {...base} page={9} onPage={onPage} />);
    expect(screen.getByRole("status")).toHaveTextContent("Showing 101 to 112 of 112");
    expect(next()).toBeDisabled();
    await user.click(previous());
    expect(onPage).toHaveBeenCalledWith(4);
  });

  it.each([
    ["first", 1, false],
    ["middle", 3, false],
    ["last", 5, false],
    ["busy", 3, true],
  ])("Has_no_axe_violations_%s", async (_state, page, busy) => {
    const { container } = render(
      <main>
        <Pager {...base} page={page} busy={busy} />
      </main>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
