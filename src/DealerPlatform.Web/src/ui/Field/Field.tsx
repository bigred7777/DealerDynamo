import { isValidElement, useId, useMemo, type ReactElement } from "react";
import shared from "../shared.module.css";
import { FieldContext, type FieldControlContext } from "./fieldContext";
import styles from "./Field.module.css";

export interface FieldProps {
  label: string;
  /** Hint shown under the label, before the control. */
  help?: string | undefined;
  /** Shown under the control; marks the control aria-invalid and is announced when it appears. */
  error?: string | undefined;
  /** Shows "(required)" in the label and marks the control aria-required (not native required: validation is the form's job). */
  required?: boolean | undefined;
  /** Exactly one TextInput, TextArea, Select or Checkbox. Its own id, if it has one, is kept and the label points at it. */
  children: ReactElement;
}

/**
 * A labelled form control with optional help and error text. The control reads the wiring from context: its id (the label's
 * htmlFor), aria-describedby (help id, then error id), aria-invalid and aria-required. Errors are written into a polite live region
 * that is always present, so a new error is announced without moving focus.
 */
export function Field({ label, help, error, required = false, children }: FieldProps) {
  const generatedId = useId();
  const childProps: unknown = isValidElement(children) ? children.props : undefined;
  const childId =
    typeof childProps === "object" && childProps !== null && "id" in childProps && typeof childProps.id === "string"
      ? childProps.id
      : undefined;
  const controlId = childId ?? `${generatedId}-control`;
  const helpId = `${generatedId}-help`;
  const errorId = `${generatedId}-error`;
  const hasHelp = help !== undefined && help !== "";
  const hasError = error !== undefined && error !== "";

  const context = useMemo<FieldControlContext>(() => {
    const describedBy = [hasHelp ? helpId : undefined, hasError ? errorId : undefined].filter(Boolean).join(" ");
    return { id: controlId, describedBy: describedBy === "" ? undefined : describedBy, invalid: hasError, required };
  }, [controlId, helpId, errorId, hasHelp, hasError, required]);

  return (
    <div className={styles.field}>
      <label className={styles.label} htmlFor={controlId}>
        {label}
        {required && <span className={styles.required}> (required)</span>}
      </label>
      {hasHelp && (
        <p id={helpId} className={styles.help}>
          {help}
        </p>
      )}
      <FieldContext value={context}>{children}</FieldContext>
      <div aria-live="polite">
        {hasError && (
          <p id={errorId} className={styles.error}>
            <span className={shared.visuallyHidden}>Error:</span> <span>{error}</span>
          </p>
        )}
      </div>
    </div>
  );
}
