import { useContext, useEffect, useRef, type ReactNode } from "react";
import { PageTitleContext } from "../../app/pageTitleContext";
import { usePageTitle } from "../../app/usePageTitle";
import styles from "./AuthLayout.module.css";

export interface AuthLayoutProps {
  /** The page's level 1 heading, and the start of the document title. */
  title: string;
  /** Id of a notice the heading should be described by, so it is read when focus lands on the heading. */
  describedBy?: string | undefined;
  children?: ReactNode;
}

/**
 * The frame of the sign-in and account pages (and the other pages outside the staff console: the dealership user's placeholder,
 * not found, access denied): the product name, a card with the page heading, and the content. Focus moves to the heading whenever
 * the title changes (each page and each step); that focus is how screen readers hear where the person now is. On a fresh load
 * (the app's first page) focus is left alone, as in the staff console. The title also
 * names the page through `usePageTitle`, which sets the document title.
 */
export function AuthLayout({ title, describedBy, children }: AuthLayoutProps) {
  const heading = useRef<HTMLHeadingElement>(null);

  usePageTitle(title);
  const titles = useContext(PageTitleContext);

  // After usePageTitle's effect (declared first), so a new title has already ended the first page. On the app's first page as
  // loaded, focus is left alone; every later page and step moves it to the heading.
  useEffect(() => {
    if (titles?.isFirstPage() === true) return;
    heading.current?.focus();
  }, [title, titles]);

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
