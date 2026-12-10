import type { ReactNode } from "react";
import { cx } from "../cx";
import type { Tone } from "../palette";
import styles from "./Pill.module.css";

export interface PillProps {
  tone: Tone;
  /** The status in words, for example "Waiting on carrier". The text carries the meaning; the colour only repeats it. */
  children: ReactNode;
}

/** A small status label. Not interactive. */
export function Pill({ tone, children }: PillProps) {
  return <span className={cx(styles.pill, styles[tone])}>{children}</span>;
}
