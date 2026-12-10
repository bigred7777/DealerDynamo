import { createContext } from "react";
import type { Tone } from "../palette";

export interface ToastOptions {
  /** Default "neutral". "bad" and "warn" start with "Problem:" and "Warning:". */
  tone?: Tone | undefined;
}

export interface ToastApi {
  /**
   * Shows a short message that dismisses itself. Never the only place an error is shown: put errors on the page too.
   * Inside an open Dialog, show errors in the dialog (a Banner) and toast only after it closes: while a modal dialog is open the
   * toast's Close button is outside its focus trap, and screen readers hear only the announcement.
   */
  show: (message: string, options?: ToastOptions) => void;
}

export const ToastContext = createContext<ToastApi | null>(null);

/** Marks the visible toast list. Dialog ignores outside clicks that start inside it, so clicking a toast never closes a dialog. */
export const toastRegionAttribute = "data-toast-region";
