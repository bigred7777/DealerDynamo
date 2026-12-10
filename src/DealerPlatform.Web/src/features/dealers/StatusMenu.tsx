import { useEffect, useId, useRef, useState, type RefObject } from "react";
import { Button } from "../../ui";
import { statusChangesFrom, type TenantStatus } from "./statusChanges";
import styles from "./StatusMenu.module.css";

export interface StatusMenuProps {
  status: TenantStatus;
  /** The "Change status" button: focus comes back here when a status dialog closes. */
  buttonRef: RefObject<HTMLButtonElement | null>;
  /** A change was chosen: open its dialog. Focus is already on the "Change status" button, so the dialog returns it there. */
  onChoose: (target: TenantStatus) => void;
}

/**
 * The "Change status" menu: a disclosure (a button with `aria-expanded`) that shows one button per change the server allows from
 * `status` (`statusChangesFrom`). Not Radix's dropdown menu, whose modal mode injects a style element that the
 * Content-Security-Policy blocks. Escape (while focus is in it) closes it and puts focus back on its button; a click outside, or
 * focus leaving it, closes it. Render nothing for a Closed dealer (the caller leaves it out).
 */
export function StatusMenu({ status, buttonRef, onChoose }: StatusMenuProps) {
  const [open, setOpen] = useState(false);
  const menuId = useId();
  const containerRef = useRef<HTMLDivElement>(null);
  const changes = statusChangesFrom(status);

  useEffect(() => {
    if (!open) return;
    const onPointerDown = (event: PointerEvent) => {
      if (event.target instanceof Node && containerRef.current?.contains(event.target) !== true) setOpen(false);
    };
    const onKeyDown = (event: KeyboardEvent) => {
      // Only while focus is in the menu: an Escape meant for something else is left alone.
      if (event.key === "Escape" && containerRef.current?.contains(document.activeElement) === true) {
        setOpen(false);
        buttonRef.current?.focus();
      }
    };
    // Focus moved to another element outside the menu (Tab past the last item): close it. A null `relatedTarget` is ignored:
    // Safari and Firefox on macOS do not focus a button on a mouse click, so focus "leaves to nothing" just before the click on an
    // item lands; clicks outside are handled by the pointerdown listener.
    const container = containerRef.current;
    const onFocusOut = (event: FocusEvent) => {
      if (event.relatedTarget instanceof Node && container?.contains(event.relatedTarget) !== true) setOpen(false);
    };
    document.addEventListener("pointerdown", onPointerDown);
    document.addEventListener("keydown", onKeyDown);
    container?.addEventListener("focusout", onFocusOut);
    return () => {
      container?.removeEventListener("focusout", onFocusOut);
      document.removeEventListener("pointerdown", onPointerDown);
      document.removeEventListener("keydown", onKeyDown);
    };
  }, [open, buttonRef]);

  return (
    <div ref={containerRef} className={styles.menu}>
      <Button
        ref={buttonRef}
        variant="secondary"
        aria-expanded={open}
        aria-controls={open ? menuId : undefined}
        onClick={() => {
          setOpen((value) => !value);
        }}
      >
        Change status
      </Button>
      {open && (
        <div id={menuId} role="group" aria-label="Change status" className={styles.popover}>
          {changes.map((change) => (
            <Button
              key={change.label}
              variant="secondary"
              className={styles.item}
              onClick={() => {
                // The dialog notes the focused element as the one to return to: the menu's own button, which stays.
                buttonRef.current?.focus();
                setOpen(false);
                onChoose(change.target);
              }}
            >
              {change.label}
            </Button>
          ))}
        </div>
      )}
    </div>
  );
}
