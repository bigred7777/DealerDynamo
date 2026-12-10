import { Button } from "../Button/Button";
import styles from "./ErrorState.module.css";

export interface ErrorStateProps {
  title: string;
  detail?: string | undefined;
  /** Adds a "Try again" button that calls this. */
  onRetry?: (() => void) | undefined;
  /** The title's heading level, to fit the page's outline. Default 2. */
  headingLevel?: 2 | 3 | 4;
}

/** Shown in place of content that failed to load. role=alert, so it is announced when it replaces the content. */
export function ErrorState({ title, detail, onRetry, headingLevel = 2 }: ErrorStateProps) {
  const Heading = `h${String(headingLevel)}` as "h2" | "h3" | "h4";
  return (
    <div className={styles.error} role="alert">
      <Heading className={styles.title}>{title}</Heading>
      {detail !== undefined && detail !== "" && <p className={styles.detail}>{detail}</p>}
      {onRetry !== undefined && (
        <Button variant="secondary" onClick={onRetry}>
          Try again
        </Button>
      )}
    </div>
  );
}
