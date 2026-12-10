import type { ReactNode } from "react";
import { Button } from "../Button/Button";
import { cx } from "../cx";
import type { Tone } from "../palette";
import styles from "./Banner.module.css";

export interface BannerAction {
  label: string;
  onClick: () => void;
}

export interface BannerProps {
  tone: Tone;
  title: string;
  children?: ReactNode;
  /** Rendered as a real button (secondary), for example Reload after a conflicting save. */
  action?: BannerAction | undefined;
}

const prefixes: Partial<Record<Tone, string>> = { bad: "Problem: ", warn: "Warning: " };

/**
 * A message across the content. Tone bad is role=alert (announced at once when it appears); every other tone is role=status
 * (announced politely when it appears or changes). Bad and warn start with the words "Problem:" and "Warning:", so the meaning
 * never depends on colour. Render it when the condition arises rather than toggling it with CSS, so it is announced.
 */
export function Banner({ tone, title, children, action }: BannerProps) {
  const prefix = prefixes[tone];
  return (
    <div role={tone === "bad" ? "alert" : "status"} className={cx(styles.banner, styles[tone])}>
      <div className={styles.text}>
        <p className={styles.title}>
          {prefix !== undefined && <span className={styles.prefix}>{prefix}</span>}
          {title}
        </p>
        {children !== undefined && children !== null && <div className={styles.body}>{children}</div>}
      </div>
      {action !== undefined && (
        <Button variant="secondary" onClick={action.onClick} className={styles.action}>
          {action.label}
        </Button>
      )}
    </div>
  );
}
