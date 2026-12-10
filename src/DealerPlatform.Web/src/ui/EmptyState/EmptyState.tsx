import type { ReactNode } from "react";
import styles from "./EmptyState.module.css";

export interface EmptyStateProps {
  title: string;
  /** More words, for example what to do next. */
  children?: ReactNode;
  /** For example a Button to add the first item. */
  action?: ReactNode;
  /** The title's heading level, to fit the page's outline. Default 2. */
  headingLevel?: 2 | 3 | 4;
}

/** Shown where a list or table has nothing in it yet. */
export function EmptyState({ title, children, action, headingLevel = 2 }: EmptyStateProps) {
  const Heading = `h${String(headingLevel)}` as "h2" | "h3" | "h4";
  return (
    <div className={styles.empty}>
      <Heading className={styles.title}>{title}</Heading>
      {children !== undefined && children !== null && <div className={styles.body}>{children}</div>}
      {action !== undefined && action !== null && <div className={styles.action}>{action}</div>}
    </div>
  );
}
