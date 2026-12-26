import { focusManager } from "@tanstack/react-query";
import { act, screen, waitFor, within } from "@testing-library/react";
import { afterEach, expect, onTestFinished, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaOptions, type CrmAreaResult } from "./crmArea";
import { crmStore, exampleStore } from "./fixtures/crm";
import type { BoardVisit, ShowroomFailure, ShowroomState } from "./fixtures/crmShowroom";
import { appSettled } from "./settled";

/** What the Showroom page's visit tests share. The store is Example Motors (Eastern Time), the clock 10:00 AM there on 18 Dec 2026. */
export const storeId = exampleStore.rooftopId;
export const noZoneStore = crmStore({ ...exampleStore, timeZone: "" });
export const paths = {
  open: `/api/showroom/${storeId}/open-visits`,
  board: `/api/showroom/${storeId}/board`,
  queue: `/api/showroom/${storeId}/up-queue`,
  end: (visit: BoardVisit) => `/api/showroom/visits/${visit.id}/depart`,
};

export function openFloor(visits: BoardVisit[], options: CrmAreaOptions & { showroom?: Partial<ShowroomState> } = {}): CrmAreaResult {
  const { showroom, ...rest } = options;
  return renderCrmArea("/crm/showroom", { ...rest, crm: { showroom: { visits: { [storeId]: visits }, ...showroom }, ...rest.crm } });
}

export const failure = (method: string, path: string, status: number, slug: string, extra: Partial<ShowroomFailure> = {}): ShowroomFailure => ({ method, path, status, slug, times: 1, ...extra });

export const here = () => screen.getByRole("region", { name: "In the showroom now" });
export const hereHeading = () => screen.getByRole("heading", { level: 2, name: "In the showroom now" });
export const left = (day = "18 Dec 2026") => screen.getByRole("region", { name: `Left on ${day}` });
/** The rows of a part, each as its text. */
export const rowsOf = (part: HTMLElement) => [...part.querySelectorAll<HTMLElement>("[data-row]")];
export const rowOf = (part: HTMLElement, name: string) => {
  const row = rowsOf(part).find((r) => r.textContent.includes(name));
  if (row === undefined) throw new Error(`No row for ${name}`);
  return row;
};
export const visitors = (part: HTMLElement) => rowsOf(part).map((r) => within(r).getByRole("heading", { level: 3 }).textContent);

/** Both parts have rows, or say there are none. */
export async function floorShown(): Promise<void> {
  // On a slow machine nothing has been asked for yet when "nothing is in flight" is first true: the page itself says when it is there.
  await waitFor(() => {
    expect(here()).toBeInTheDocument();
    expect(screen.queryAllByRole("status", { name: /^Loading/ })).toEqual([]);
  });
  await appSettled();
}

export const gets = (app: CrmAreaResult, path: string) => app.crm.showroomRequests.filter((r) => r.method === "GET" && r.path === path);
export const writes = (app: CrmAreaResult) => app.crm.showroomRequests.filter((r) => r.method !== "GET");
export const meReads = (app: CrmAreaResult) => app.account.requests.filter((r) => r.path === "/api/me").length;

/** The window loses focus and gets it back: what is on screen is read again. */
export function comeBack(): void {
  act(() => {
    focusManager.setFocused(false);
    focusManager.setFocused(true);
  });
}
// After the test, not in `comeBack`: letting go of the focus counts as coming back once more.
afterEach(() => {
  focusManager.setFocused(undefined);
});

/** As `comeBack`, and waits for the answers. */
export async function returnToWindow(): Promise<void> {
  comeBack();
  await appSettled();
}

/** No axe violation in `part` (default: the whole page). */
export async function noAxeViolations(part: Element = document.body): Promise<void> {
  await appSettled();
  expect(await axe(part)).toHaveNoViolations();
}

/** A clock the test moves, on fake timers that start at the same time (never this computer's); `pass` moves both. */
export function movingClock(start: string) {
  vi.useFakeTimers({ shouldAdvanceTime: true });
  vi.setSystemTime(start);
  let at = Date.parse(start);
  return {
    now: () => new Date(at),
    pass: (ms: number) => {
      at += ms;
      return act(async () => {
        await vi.advanceTimersByTimeAsync(ms);
      });
    },
  };
}

/**
 * Holds the time limit of every write from now on (`AbortSignal.timeout`, which fake timers do not move): `pass` lets the time of all of
 * them be over, and `ms` says how long each was given.
 */
export function heldLimits() {
  const held: AbortController[] = [];
  const ms: number[] = [];
  const spy = vi.spyOn(AbortSignal, "timeout").mockImplementation((time) => {
    ms.push(time);
    const limit = new AbortController();
    held.push(limit);
    return limit.signal;
  });
  onTestFinished(() => {
    spy.mockRestore();
  });
  return {
    ms,
    pass: () => {
      act(() => {
        for (const limit of held.splice(0)) limit.abort(new DOMException("The operation timed out.", "TimeoutError"));
      });
    },
  };
}
