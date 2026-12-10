import type { ComponentPropsWithRef } from "react";
import { cx } from "../cx";
import { useFieldControlProps } from "../Field/fieldContext";
import styles from "./TextInput.module.css";

export type TextInputProps = ComponentPropsWithRef<"input">;

/** A single-line text input (type defaults to "text"). Inside a Field it is labelled and described by it. Spreads React Hook Form's register(). */
export function TextInput({ type = "text", className, id, "aria-describedby": describedBy, ...rest }: TextInputProps) {
  const field = useFieldControlProps({ id, "aria-describedby": describedBy });
  return <input {...field} {...rest} type={type} className={cx(styles.input, className)} />;
}
