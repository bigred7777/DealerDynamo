import { useParams } from "react-router";
import { dealerTabs, paths, type DealerTab } from "../../app/paths";
import { usePageTitle } from "../../app/usePageTitle";
import { PageHeader, type BreadcrumbItem } from "../../ui";
import { InviteFailedBanner } from "../dealers/InviteFailedBanner";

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
 * A tab of a dealer's page, until Tasks 10 to 15 build it. It shows the "invitation could not be sent" banner when the new-dealer
 * page sent the person here with that news (Task 10 moves the banner to the real dealer page).
 */
export function DealerTabPlaceholderPage({ tab }: { tab: DealerTab }) {
  const { tenantId = "" } = useParams();
  const label = dealerTabs.find((item) => item.tab === tab)?.label ?? tab;
  return (
    <>
      <StaffPlaceholderPage title={label} breadcrumb={[{ label: "Dealers", to: paths.dealers }, { label }]} />
      <InviteFailedBanner tenantId={tenantId} />
    </>
  );
}
