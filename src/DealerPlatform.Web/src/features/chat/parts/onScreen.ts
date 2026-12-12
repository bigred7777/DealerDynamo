import { createContext, useContext, useEffect, useState, useSyncExternalStore } from "react";

/**
 * Whether an element is on screen: `watch(element, onChange)` calls `onChange` with each change and returns a function that stops
 * watching. The app's default uses `IntersectionObserver`; where there is none (jsdom), the element counts as on screen. Tests that are
 * about it provide their own through `OnScreenContext`.
 */
export type WatchOnScreen = (element: Element, onChange: (onScreen: boolean) => void) => () => void;

export const intersectionWatcher: WatchOnScreen = (element, onChange) => {
  if (typeof IntersectionObserver === "undefined") {
    onChange(true);
    return () => undefined;
  }
  const observer = new IntersectionObserver((entries) => {
    const last = entries.at(-1);
    if (last !== undefined) onChange(last.isIntersecting);
  });
  observer.observe(element);
  return () => {
    observer.disconnect();
  };
};

export const OnScreenContext = createContext<WatchOnScreen>(intersectionWatcher);

/** Whether `element` (null: none yet) is on screen. */
export function useOnScreen(element: Element | null): boolean {
  const watch = useContext(OnScreenContext);
  const [seen, setSeen] = useState<{ element: Element | null; onScreen: boolean }>({ element: null, onScreen: false });
  useEffect(() => {
    if (element === null) return undefined;
    return watch(element, (onScreen) => {
      setSeen({ element, onScreen });
    });
  }, [element, watch]);
  return seen.element === element && seen.onScreen;
}

const subscribeVisibility = (listener: () => void) => {
  document.addEventListener("visibilitychange", listener);
  return () => {
    document.removeEventListener("visibilitychange", listener);
  };
};

/** Whether the document is visible (not a hidden tab or a minimised window). */
export function useDocumentVisible(): boolean {
  return useSyncExternalStore(subscribeVisibility, () => document.visibilityState === "visible");
}
