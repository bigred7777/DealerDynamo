import { useId } from "react";
import { dealerTabs, type DealerTab } from "../../app/paths";
import { usePageTitle } from "../../app/usePageTitle";
import { PageHeader, type BreadcrumbItem } from "../../ui";
import { useDealer, useDealerTenantId } from "../dealers/useDealer";
import styles from "./StaffPlaceholderPage.module.css";

export interface StaffPlaceholderPageProps {
  title: string;
  breadcrumb?: BreadcrumbItem[] | undefined;
}

/** A staff page that a later task builds: its title only, inside the shell. */
export function StaffPlaceholderPage({ title, breadcrumb }: StaffPlaceholderPageProps) {
  usePageTitle(title);
  return <PageHeader title={title} breadcrumb={breadcrumb} />;
}

/**
 * A tab of a dealer's page, until Tasks 11 to 15 build it: rendered inside `DealerLayout` (which owns the page heading, the title
 * and the invitation banner), so it shows only the tab's name as a section heading and, for a Closed dealer, that the tab is
 * read-only. It reads the dealer as every tab page does: `useDealer`, nothing until it has loaded.
 */
export function DealerTabPlaceholderPage({ tab }: { tab: DealerTab }) {
  const { tenant, isClosed } = useDealer(useDealerTenantId());
  const headingId = useId();
  const label = dealerTabs.find((item) => item.tab === tab)?.label ?? tab;
  if (tenant === undefined) return null;
  return (
    <section aria-labelledby={headingId}>
      <h2 id={headingId} className={styles.heading}>
        {label}
      </h2>
      <p className={styles.text}>This part of the dealer's page is not built yet.</p>
      {isClosed && <p className={styles.text}>The dealer is closed, so nothing on this tab can be changed.</p>}
    </section>
  );
}
