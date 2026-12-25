/**
 * Where focus belongs in the up queue when the button that had it may be gone (a move to an end, a removal, a re-read, a lost
 * permission). The panel marks its rows with `data-member` (the person's id) and its buttons with `data-control`.
 */
export type QueueControl = "up" | "down" | "remove" | "membership" | "presence";

export interface QueuePlace {
  control: QueueControl | undefined;
  /** The row's person and place in the list; undefined for one's own actions under it. */
  row: { userId: string; index: number } | undefined;
}

const rowsOf = (panel: HTMLElement) => [...panel.querySelectorAll<HTMLElement>("[data-member]")];
const buttonIn = (within: HTMLElement | undefined, control: QueueControl | undefined) =>
  control === undefined ? null : (within?.querySelector<HTMLElement>(`[data-control="${control}"]`) ?? null);

/** The place of a button of the panel, to find it, or what replaced it, later. */
export function placeOf(panel: HTMLElement, element: Element): QueuePlace {
  const control = element.closest<HTMLElement>("[data-control]")?.dataset["control"] as QueueControl | undefined;
  const row = element.closest<HTMLElement>("[data-member]");
  const userId = row?.dataset["member"];
  return { control, row: row === null || userId === undefined ? undefined : { userId, index: rowsOf(panel).indexOf(row) } };
}

/**
 * The same person's same button; else their other move button, then Remove; else the row now in that place (or the last one); else the
 * first of one's own actions; else the panel's heading. For one's own actions, the button now in the same place, then the other one.
 */
export function focusTarget(panel: HTMLElement, place: QueuePlace): HTMLElement | null {
  const rows = rowsOf(panel);
  const { control, row } = place;
  const inRow = (element: HTMLElement | undefined) => {
    const others: QueueControl[] = control === "remove" ? ["remove"] : [control ?? "up", "up", "down", "remove"];
    return others.map((c) => buttonIn(element, c)).find((b) => b !== null) ?? null;
  };
  const own = () => buttonIn(panel, "membership") ?? buttonIn(panel, "presence");
  const heading = panel.querySelector<HTMLElement>("h2");
  if (row !== undefined) return inRow(rows.find((r) => r.dataset["member"] === row.userId)) ?? inRow(rows[row.index] ?? rows.at(-1)) ?? own() ?? heading;
  if (control !== undefined) return buttonIn(panel, control) ?? own() ?? heading;
  return heading;
}
