import { createContext } from "react";
import type { Tone } from "../palette";

/** A link shown after a toast's message: an address inside the app (a router link), and its words. */
export interface ToastLink {
  label: string;
  to: string;
}

export interface ToastOptions {
  /** Default "neutral". "bad" and "warn" start with "Problem:" and "Warning:". */
  tone?: Tone | undefined;
  /**
   * A link after the message, reached by Tab like the Close button; it is not read in the announcement. Following it closes the toast.
   * What a toast says or links to must also be on a page: a toast goes by itself.
   */
  link?: ToastLink | undefined;
}

export interface ToastApi {
  /**
   * Shows a short message that dismisses itself. Never the only place an error is shown: put errors on the page too.
   * Inside an open Dialog, show errors in the dialog (a Banner) and toast only after it closes: while a modal dialog is open the
   * toast's Close button is outside its focus trap, and screen readers hear only the announcement.
   */
  show: (message: string, options?: ToastOptions) => number;
  /** Removes one toast, by the number `show` gave (nothing if it has gone already). Focus inside it goes back as on Close. */
  dismiss: (id: number) => void;
  /** Removes every toast at once (the app calls it when a session ends, so nothing from it shows on the sign-in page). */
  dismissAll: () => void;
}

export const ToastContext = createContext<ToastApi | null>(null);

/** Marks the visible toast list. Dialog ignores outside clicks that start inside it, so clicking a toast never closes a dialog. */
export const toastRegionAttribute = "data-toast-region";
