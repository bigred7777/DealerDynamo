import { useLayoutEffect, useRef, type FocusEvent, type RefObject } from "react";

/** Where a control of a visit list is: its row (`data-row`, the visit's id), that row's place, and which control (`data-control`). */
export interface VisitPlace {
  row: { id: string; index: number } | undefined;
  control: string | undefined;
}

const rowsIn = (part: HTMLElement) => [...part.querySelectorAll<HTMLElement>("[data-row]")];

export function placeIn(part: HTMLElement, element: Element): VisitPlace {
  const row = element.closest<HTMLElement>("[data-row]");
  const id = row?.dataset["row"];
  return {
    row: row === null || id === undefined ? undefined : { id, index: rowsIn(part).indexOf(row) },
    control: element.closest<HTMLElement>("[data-control]")?.dataset["control"],
  };
}

/**
 * The same visit's same control; else its End visit (a handover's buttons go when the visit is one's own); else that control, or End visit, of
 * the row now in its place (or the last one); else the part's heading.
 */
export function visitTarget(part: HTMLElement, { row, control }: VisitPlace): HTMLElement | null {
  const heading = part.querySelector<HTMLElement>("h2");
  if (row === undefined || control === undefined) return heading;
  const rows = rowsIn(part);
  const inRow = (element: HTMLElement | undefined) =>
    element?.querySelector<HTMLElement>(`[data-control="${control}"]`) ?? element?.querySelector<HTMLElement>('[data-control="end"]') ?? null;
  return inRow(rows.find((r) => r.dataset["row"] === row.id)) ?? inRow(rows[row.index] ?? rows.at(-1)) ?? heading;
}

/**
 * Keeps focus off the page's body when a focused control of the part goes (its row left the list, Try again worked): after each change on
 * screen, and only if focus was in the part, `visitTarget` gets it. Spread the handlers on the part's section.
 */
export function useKeepFocus(part: RefObject<HTMLElement | null>) {
  const focused = useRef<VisitPlace | undefined>(undefined);
  useLayoutEffect(() => {
    const section = part.current;
    if (section === null || focused.current === undefined) return;
    const active = document.activeElement;
    if (active !== null && section.contains(active)) {
      focused.current = placeIn(section, active);
      return;
    }
    if (active !== null && active !== document.body) return;
    visitTarget(section, focused.current)?.focus();
  });
  return {
    onFocus: (event: FocusEvent<HTMLElement>) => {
      focused.current = placeIn(event.currentTarget, event.target);
    },
    onBlur: (event: FocusEvent<HTMLElement>) => {
      // The window losing focus blurs the control too, but it stays the page's active element.
      if (document.activeElement !== event.target) focused.current = undefined;
    },
  };
}
