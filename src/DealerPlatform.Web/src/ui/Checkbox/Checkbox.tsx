import { useId, type ComponentPropsWithRef } from "react";
import { cx } from "../cx";
import { useFieldControlProps } from "../Field/fieldContext";
import styles from "./Checkbox.module.css";

export interface CheckboxProps extends Omit<ComponentPropsWithRef<"input">, "type"> {
  /** The option's own label, shown beside the box. Inside a Field the Field's label names the question and this one the option. */
  label: string;
}

/** A native checkbox with its own label. Works alone or inside a Field. Spreads React Hook Form's register(). */
export function Checkbox({ label, className, id, "aria-describedby": describedBy, ...rest }: CheckboxProps) {
  const generatedId = useId();
  const field = useFieldControlProps({ id, "aria-describedby": describedBy });
  const inputId = field.id ?? generatedId;
  return (
    <span className={cx(styles.checkbox, className)}>
      <input {...field} {...rest} id={inputId} type="checkbox" className={styles.input} />
      <label className={styles.label} htmlFor={inputId}>
        {label}
      </label>
    </span>
  );
}
