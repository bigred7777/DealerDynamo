import type { ComponentPropsWithRef } from "react";
import { cx } from "../cx";
import { useFieldControlProps } from "../Field/fieldContext";
import styles from "./Select.module.css";

export type SelectProps = ComponentPropsWithRef<"select">;

/** A native select; pass <option> elements as children. Inside a Field it is labelled and described by it. Spreads React Hook Form's register(). */
export function Select({ className, id, "aria-describedby": describedBy, ...rest }: SelectProps) {
  const field = useFieldControlProps({ id, "aria-describedby": describedBy });
  return <select {...field} {...rest} className={cx(styles.select, className)} />;
}
