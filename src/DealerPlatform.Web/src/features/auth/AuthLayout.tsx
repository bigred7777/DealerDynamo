import { useContext, useEffect, useRef, type ReactNode } from "react";
import { PageTitleContext } from "../../app/pageTitleContext";
import { usePageTitle } from "../../app/usePageTitle";
import styles from "./AuthLayout.module.css";

export interface AuthLayoutProps {
  /** The page's level 1 heading, and the start of the document title. */
  title: string;
  /**
   * Which step of the page this is, for a page that shows several steps under one route (for example the form, then "Check your
   * email"). A change of step moves focus to the heading. Pages with one step leave it out.
   */
  step?: string | undefined;
  /** Id of a notice the heading should be described by, so it is read when focus lands on the heading. */
  describedBy?: string | undefined;
  children?: ReactNode;
}

/**
 * The frame of the sign-in and account pages (and the other pages outside the staff console: the dealership user's placeholder,
 * not found, access denied): the product name, a card with the page heading, and the content. Focus moves to the heading when the
 * page arrives (on mount) and when its `step` changes; that focus is how screen readers hear where the person now is. A change of
 * title alone never moves focus, so a title can change while someone is typing. On a fresh load (the app's first page) focus is
 * left alone, as in the staff console. The title also names the page through `usePageTitle`, which sets the document title.
 */
export function AuthLayout({ title, step, describedBy, children }: AuthLayoutProps) {
  const heading = useRef<HTMLHeadingElement>(null);
  const shownStep = useRef(step);

  usePageTitle(title);
  const titles = useContext(PageTitleContext);

  // Runs on mount and when `step` changes (`titles` never changes). On mount the first-page rule applies: the app's first page as
  // loaded keeps focus where it is. A change of step always moves focus. The step is compared with the last one shown, not with a
  // "mounted" flag, so an effect that React runs twice on mount (StrictMode) still counts as the mount.
  useEffect(() => {
    const stepChanged = shownStep.current !== step;
    shownStep.current = step;
    if (!stepChanged && titles?.isFirstPage() === true) return;
    heading.current?.focus();
  }, [step, titles]);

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
