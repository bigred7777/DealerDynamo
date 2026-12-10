import { useEffect, useRef, type ReactNode } from "react";
import styles from "./AuthLayout.module.css";

export interface AuthLayoutProps {
  /** The page's level 1 heading, and the start of the document title. */
  title: string;
  /** Id of a notice the heading should be described by, so it is read when focus lands on the heading. */
  describedBy?: string | undefined;
  children?: ReactNode;
}

/**
 * The frame of the sign-in and account pages: the product name, a card with the page heading, and the content. Focus moves to the
 * heading whenever the title changes (each page and each step), so screen readers announce where the person now is, and the
 * document title follows it. (Task 7 owns the app-wide title mechanism and may replace this.)
 */
export function AuthLayout({ title, describedBy, children }: AuthLayoutProps) {
  const heading = useRef<HTMLHeadingElement>(null);

  useEffect(() => {
    document.title = `${title} | DealerDynamo`;
    heading.current?.focus();
  }, [title]);

  return (
    <main className={styles.page}>
      <p className={styles.product}>DealerDynamo</p>
      <div className={styles.card}>
        <h1 ref={heading} tabIndex={-1} aria-describedby={describedBy} className={styles.title}>
          {title}
        </h1>
        {children}
      </div>
    </main>
  );
}
