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
 * A tab of a dealer's page, until Tasks 11 to 15 build it: rendered inside `DealerLayout`, which owns the page heading, the title,
 * the tab's h2 and the invitation banner. It says the tab is not built yet and, for a Closed dealer, that the tab is read-only. It
 * reads the dealer as every tab page does: `useDealer`, nothing until it has loaded.
 */
export function DealerTabPlaceholderPage() {
  const { tenant, isClosed } = useDealer(useDealerTenantId());
  if (tenant === undefined) return null;
  return (
    <>
      <p className={styles.text}>This part of the dealer's page is not built yet.</p>
      {isClosed && <p className={styles.text}>The dealer is closed, so nothing on this tab can be changed.</p>}
    </>
  );
}
