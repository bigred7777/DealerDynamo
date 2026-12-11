import type { ComponentPropsWithRef, MouseEvent } from "react";
import { cx } from "../cx";
import shared from "../shared.module.css";
import spinner from "../Spinner/Spinner.module.css";
import styles from "./Button.module.css";

export type ButtonVariant = "primary" | "secondary" | "danger" | "link";

export interface ButtonProps extends ComponentPropsWithRef<"button"> {
  variant: ButtonVariant;
  /**
   * Work started by this button is under way. The button is marked aria-disabled and ignores clicks, Enter and Space (and does not
   * submit its form), but keeps focus, and "Working" is announced. Its accessible name does not change.
   */
  busy?: boolean;
  /**
   * `aria-disabled` (without `busy`): the button stays focusable, is announced as unavailable, looks like a disabled button and
   * ignores clicks (and does not submit its form), for a control that must keep focus while something else is under way.
   */
}

/** A button. `type` defaults to "button": pass type="submit" for a form's submit button. */
export function Button({
  variant,
  busy = false,
  type = "button",
  className,
  disabled,
  onClick,
  children,
  "aria-disabled": ariaDisabled,
  ...rest
}: ButtonProps) {
  function handleClick(event: MouseEvent<HTMLButtonElement>) {
    if (busy || ariaDisabled === true || ariaDisabled === "true") {
      // Also stops a submit button from submitting its form.
      event.preventDefault();
      return;
    }
    onClick?.(event);
  }

  const classes = cx(styles.button, styles[variant], busy && styles.busy, className);

  return (
    <>
      <button
        {...rest}
        // A natively disabled button drops keyboard focus; while busy it stays focusable and is disabled for assistive technology.
        type={type}
        disabled={busy ? undefined : disabled}
        aria-disabled={busy ? true : ariaDisabled}
        className={classes}
        onClick={handleClick}
      >
        {busy && <span className={cx(spinner.wheel, styles.wheel)} aria-hidden="true" />}
        {children}
      </button>
      {/* Always present, so filling it is announced. Absolutely positioned, so it takes no space in flex or grid layouts. */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
        {busy ? "Working" : null}
      </span>
    </>
  );
}
