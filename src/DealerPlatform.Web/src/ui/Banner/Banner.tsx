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
  /**
   * Default true: the banner is a live region (alert or status). False when the page says the same through its own always-present
   * polite announcer, so it is not spoken twice.
   */
  live?: boolean | undefined;
}

const prefixes: Partial<Record<Tone, string>> = { bad: "Problem: ", warn: "Warning: " };

/**
 * A message across the content. Tone bad is role=alert, which screen readers reliably announce when it is mounted. Every other
 * tone is role=status: a status mounted with its content already inside is often not announced, so when the announcement matters
 * for those tones, mount the banner empty and then fill it, or pair it with a toast. Bad and warn start with the words "Problem:"
 * and "Warning:", so the meaning never depends on colour. Mount banners when the condition arises; do not toggle them with CSS.
 */
export function Banner({ tone, title, children, action, live = true }: BannerProps) {
  const prefix = prefixes[tone];
  return (
    <div role={live ? (tone === "bad" ? "alert" : "status") : undefined} className={cx(styles.banner, styles[tone])}>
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
