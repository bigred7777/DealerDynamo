import type { ComponentPropsWithRef } from "react";
import { cx } from "../cx";
import { useFieldControlProps } from "../Field/fieldContext";
import styles from "./TextArea.module.css";

export type TextAreaProps = ComponentPropsWithRef<"textarea">;

/**
 * A multi-line text input (3 rows unless `rows` says otherwise). Inside a Field it is labelled and described by it. Spreads React
 * Hook Form's register().
 */
export function TextArea({ rows = 3, className, id, "aria-describedby": describedBy, ...rest }: TextAreaProps) {
  const field = useFieldControlProps({ id, "aria-describedby": describedBy });
  return <textarea {...field} {...rest} rows={rows} className={cx(styles.textarea, className)} />;
}
