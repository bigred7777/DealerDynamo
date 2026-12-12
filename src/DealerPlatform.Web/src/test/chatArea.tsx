import type { ReactElement } from "react";
import { RealtimeProvider } from "../app/RealtimeProvider";
import { intersectionWatcher, OnScreenContext, type WatchOnScreen } from "../features/chat/parts/onScreen";
import { renderWithProviders, type RenderWithProvidersResult } from "./render";

/** A controllable on-screen watcher: everything it watches is on screen or not, as the test says. */
export interface FakeOnScreen {
  watch: WatchOnScreen;
  /** Every watched element is now on screen (true) or not. */
  set(onScreen: boolean): void;
}

export function fakeOnScreen(initial = true): FakeOnScreen {
  let current = initial;
  const listeners = new Set<(onScreen: boolean) => void>();
  return {
    watch: (_element, onChange) => {
      listeners.add(onChange);
      onChange(current);
      return () => {
        listeners.delete(onChange);
      };
    },
    set: (onScreen) => {
      current = onScreen;
      for (const listener of [...listeners]) listener(onScreen);
    },
  };
}

export interface RenderChatOptions {
  /** Which hub the fake realtime connection stands for. Default "dealer". */
  kind?: "dealer" | "staff";
  route?: string;
  /** Default: the app's watcher (in jsdom, everything is on screen). */
  onScreen?: FakeOnScreen;
}

/**
 * Renders a chat piece as the app would (inside a page's main landmark): the providers, a realtime connection (the fake) for the session, and the on-screen watcher.
 * Deliver nudges with `fakeRealtime().emit(...)` inside `act`, or the chat fixture's `deliver`.
 */
export function renderChat(ui: ReactElement, { kind = "dealer", route, onScreen }: RenderChatOptions = {}): RenderWithProvidersResult {
  return renderWithProviders(
    <RealtimeProvider session={{ kind, accountId: "00000000-0000-4000-a000-000000000001" }}>
      <OnScreenContext value={onScreen?.watch ?? intersectionWatcher}>
        <main>{ui}</main>
      </OnScreenContext>
    </RealtimeProvider>,
    route === undefined ? {} : { route },
  );
}
