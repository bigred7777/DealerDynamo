import type { ReactNode } from "react";
import { Link } from "react-router";
import styles from "./PageHeader.module.css";

export interface BreadcrumbItem {
  label: string;
  /** App route to link to. Leave it out for the current page, which should be the last item. */
  to?: string | undefined;
}

export interface PageHeaderProps {
  /** The page's level 1 heading. */
  title: string;
  /** Trail from the top of the app to this page; items with `to` are router links, the last item is marked aria-current="page". */
  breadcrumb?: BreadcrumbItem[] | undefined;
  /** Buttons or links for the page, for example "Add dealer group". */
  actions?: ReactNode;
  /** The id of an element that describes the page (a notice shown on arrival): read with the h1 when it takes focus. */
  describedBy?: string | undefined;
}

/** The top of a page: breadcrumb, h1 and actions. Must be rendered inside the router, and inside <main> (its <header> is then a plain
 * section header, not a second banner landmark). */
export function PageHeader({ title, breadcrumb, actions, describedBy }: PageHeaderProps) {
  return (
    <header className={styles.header}>
      <div className={styles.titles}>
        {breadcrumb !== undefined && breadcrumb.length > 0 && (
          <nav aria-label="Breadcrumb" className={styles.breadcrumb}>
            <ol className={styles.trail}>
              {breadcrumb.map((item, index) => {
                const current = index === breadcrumb.length - 1;
                return (
                  <li key={`${String(index)}-${item.label}`} className={styles.crumb}>
                    {item.to !== undefined && !current ? (
                      <Link to={item.to}>{item.label}</Link>
                    ) : (
                      <span aria-current={current ? "page" : undefined}>{item.label}</span>
                    )}
                  </li>
                );
              })}
            </ol>
          </nav>
        )}
        {/* Focusable by script only: the console moves focus here when a page opens (see Shell). */}
        <h1 tabIndex={-1} className={styles.title} aria-describedby={describedBy}>
          {title}
        </h1>
      </div>
      {actions !== undefined && actions !== null && <div className={styles.actions}>{actions}</div>}
    </header>
  );
}
