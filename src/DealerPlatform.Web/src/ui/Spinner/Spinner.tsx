import { cx } from "../cx";
import shared from "../shared.module.css";
import styles from "./Spinner.module.css";

export interface SpinnerProps {
  /** What is happening, for example "Loading dealers". It is the status's accessible name and its text. */
  label: string;
  /** Show the label next to the wheel; by default only screen readers get it. */
  showLabel?: boolean;
}

/** A turning wheel with a status role: screen readers announce the label when the spinner appears. */
export function Spinner({ label, showLabel = false }: SpinnerProps) {
  return (
    <span role="status" aria-label={label} className={styles.spinner}>
      <span className={styles.wheel} aria-hidden="true" />
      <span className={cx(showLabel ? styles.label : shared.visuallyHidden)}>{label}</span>
    </span>
  );
}
