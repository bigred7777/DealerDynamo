import { createContext } from "react";
import type { Tone } from "../palette";

export interface ToastOptions {
  /** Default "neutral". "bad" and "warn" start with "Problem:" and "Warning:". */
  tone?: Tone | undefined;
}

export interface ToastApi {
  /** Shows a short message that dismisses itself. Never the only place an error is shown: put errors on the page too. */
  show: (message: string, options?: ToastOptions) => void;
}

export const ToastContext = createContext<ToastApi | null>(null);
