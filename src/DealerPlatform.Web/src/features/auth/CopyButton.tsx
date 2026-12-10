import { useEffect, useRef, useState } from "react";
import { Button } from "../../ui";

export interface CopyButtonProps {
  /** The button's words, such as "Copy key". */
  label: string;
  /** What goes on the clipboard. Never logged. */
  text: string;
}

/**
 * Copies `text` to the clipboard and says so in a polite live region next to the button. If the browser refuses, it says how to
 * copy by hand instead. Paste and manual selection are never blocked.
 */
export function CopyButton({ label, text }: CopyButtonProps) {
  const [status, setStatus] = useState("");
  const timer = useRef<number | undefined>(undefined);

  useEffect(
    () => () => {
      window.clearTimeout(timer.current);
    },
    [],
  );

  const copy = async () => {
    window.clearTimeout(timer.current);
    try {
      await navigator.clipboard.writeText(text);
      setStatus("Copied.");
    } catch {
      setStatus("Could not copy. Select the text and copy it yourself.");
    }
    timer.current = window.setTimeout(() => {
      setStatus("");
    }, 5000);
  };

  return (
    <span>
      <Button variant="secondary" onClick={() => void copy()}>
        {label}
      </Button>{" "}
      <span aria-live="polite">{status}</span>
    </span>
  );
}
