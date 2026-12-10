import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import shared from "../shared.module.css";
import { Table, type Column } from "./Table";

const hidden = shared.visuallyHidden as string;

interface Dealer {
  id: string;
  name: string;
  stores: number;
}

const rows: Dealer[] = [
  { id: "d-1", name: "Example Motors", stores: 4 },
  { id: "d-2", name: "Sample Auto Group", stores: 1 },
];

const columns: Column<Dealer>[] = [
  { key: "name", header: "Dealer group", cell: (row) => row.name, rowHeader: true },
  { key: "stores", header: "Stores", cell: (row) => row.stores, align: "end" },
  { key: "actions", header: "Actions", cell: (row) => <a href={`#${row.id}`}>Open {row.name}</a>, hideHeader: true },
];

describe("Table", () => {
  it("renders a real table named by its visually hidden caption", () => {
    render(<Table columns={columns} rows={rows} rowKey={(row) => row.id} caption="Dealer groups" empty="No dealers yet." />);
    const table = screen.getByRole("table", { name: "Dealer groups" });
    expect(table.tagName).toBe("TABLE");
    const caption = table.querySelector("caption");
    expect(caption).toHaveTextContent("Dealer groups");
    expect(caption).toHaveClass(hidden);
  });

  it("uses column headers with scope=col, including a visually hidden one", () => {
    render(<Table columns={columns} rows={rows} rowKey={(row) => row.id} caption="Dealer groups" empty="No dealers yet." />);
    const headers = screen.getAllByRole("columnheader");
    expect(headers.map((th) => th.textContent)).toEqual(["Dealer group", "Stores", "Actions"]);
    for (const th of headers) {
      expect(th.tagName).toBe("TH");
      expect(th).toHaveAttribute("scope", "col");
    }
    expect(within(headers[2] as HTMLElement).getByText("Actions")).toHaveClass(hidden);
    expect(headers[1]).toHaveAttribute("data-align", "end");
  });

  it("renders one row per item with cells from the columns, and row headers where asked", () => {
    render(<Table columns={columns} rows={rows} rowKey={(row) => row.id} caption="Dealer groups" empty="No dealers yet." />);
    const bodyRows = screen.getAllByRole("row").slice(1);
    expect(bodyRows).toHaveLength(2);
    const first = bodyRows[0] as HTMLElement;
    expect(within(first).getByRole("rowheader", { name: "Example Motors" })).toHaveAttribute("scope", "row");
    expect(within(first).getAllByRole("cell").map((td) => td.textContent)).toEqual(["4", "Open Example Motors"]);
    expect(within(first).getByRole("cell", { name: "4" })).toHaveAttribute("data-align", "end");
    expect(within(first).getByRole("rowheader")).not.toHaveAttribute("data-align");
  });

  it("shows empty in place of the body rows and keeps the header", () => {
    render(<Table columns={columns} rows={[]} rowKey={(row) => row.id} caption="Dealer groups" empty="No dealers yet." />);
    expect(screen.getAllByRole("columnheader")).toHaveLength(3);
    const cell = screen.getByRole("cell", { name: "No dealers yet." });
    expect(cell).toHaveAttribute("colspan", "3");
  });

  it("scrolls inside its own labelled region that keyboard users can reach", async () => {
    const user = userEvent.setup();
    render(<Table columns={columns} rows={rows} rowKey={(row) => row.id} caption="Dealer groups" empty="No dealers yet." />);
    const region = screen.getByRole("region", { name: "Dealer groups" });
    await user.tab();
    expect(region).toHaveFocus();
    await user.tab();
    expect(screen.getByRole("link", { name: "Open Example Motors" })).toHaveFocus();
  });

  it("gives two tables on one page different caption ids", () => {
    render(
      <>
        <Table columns={columns} rows={rows} rowKey={(row) => row.id} caption="First" empty="None" />
        <Table columns={columns} rows={rows} rowKey={(row) => row.id} caption="Second" empty="None" />
      </>,
    );
    expect(screen.getByRole("region", { name: "First" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Second" })).toBeInTheDocument();
  });

  it("has no axe violations, with rows and empty", async () => {
    const { container } = render(
      <div>
        <Table columns={columns} rows={rows} rowKey={(row) => row.id} caption="Dealer groups" empty="No dealers yet." />
        <Table columns={columns} rows={[]} rowKey={(row) => row.id} caption="Closed dealer groups" empty="No dealers yet." />
      </div>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
