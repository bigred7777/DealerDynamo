import { useId } from "react";
import { cx } from "../cx";
import { TextInput, type TextInputProps } from "../TextInput/TextInput";
import styles from "./DateInput.module.css";

export interface DateInputProps extends Omit<TextInputProps, "type"> {
  /**
   * The chosen day in the house style, shown beside the control and read first in its description, for example "Friday, 18 Dec
   * 2026" (`formatDayLong` in the CRM area): the browser shows the value in its own format. The caller works it out from the value.
   */
  echo?: string | undefined;
}

/**
 * A native date input (`type="date"`). Its value is a calendar day, "yyyy-MM-dd", or "" when empty or not yet a whole date; never a
 * Date. `min` and `max` are days in the same form, worked out by the caller (the store's today from the injected clock); the browser's
 * picker keeps to them, and the form's own validation decides about a day typed outside them (forms are `noValidate`). Inside a Field
 * it is labelled and described by it; spreads React Hook Form's register(). It reads no clock and knows no time zone.
 */
export function DateInput(props: DateInputProps) {
  return <DayOrTimeInput {...props} type="date" />;
}

/** The two native inputs, date and time: a TextInput with the echo beside it. Shared with TimeInput. */
export function DayOrTimeInput({ echo, className, "aria-describedby": describedBy, ...rest }: TextInputProps & { echo?: string | undefined }) {
  const echoId = useId();
  const hasEcho = echo !== undefined && echo !== "";
  const own = [hasEcho ? echoId : undefined, describedBy].filter(Boolean).join(" ");
  return (
    <span className={styles.control}>
      <TextInput {...rest} aria-describedby={own === "" ? undefined : own} className={cx(styles.input, className)} />
      {hasEcho && (
        <span id={echoId} className={styles.echo}>
          {echo}
        </span>
      )}
    </span>
  );
}
