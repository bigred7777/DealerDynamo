import { cx } from "../cx";
import styles from "./ProgressBar.module.css";

export interface ProgressBarProps {
  value: number;
  max: number;
  /** The accessible name, for example "Texts used this month". */
  label: string;
  /** The value in words, shown beside the bar and announced instead of a bare percentage, for example "8,214 used, 82%". */
  valueText?: string | undefined;
  /** Fill colour; the words, not the colour, carry any warning. Default "info". */
  tone?: "info" | "warn" | "bad";
}

/** A native <progress> element: its fill comes from value and max, so no inline width is needed (Content-Security-Policy). */
export function ProgressBar({ value, max, label, valueText, tone = "info" }: ProgressBarProps) {
  const safeMax = Number.isFinite(max) && max > 0 ? max : 1;
  const safeValue = Number.isFinite(value) && max > 0 ? Math.min(Math.max(value, 0), safeMax) : 0;
  const percent = Math.round((safeValue / safeMax) * 100);
  return (
    <div className={styles.progress}>
      <progress
        className={cx(styles.bar, styles[tone])}
        value={safeValue}
        max={safeMax}
        aria-label={label}
        aria-valuetext={valueText}
      >
        {percent}%
      </progress>
      {valueText !== undefined && (
        // The bar announces the same words through aria-valuetext.
        <span className={styles.valueText} aria-hidden="true">
          {valueText}
        </span>
      )}
    </div>
  );
}
