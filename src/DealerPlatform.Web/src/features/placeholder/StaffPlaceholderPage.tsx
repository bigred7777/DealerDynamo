import { dealerTabs, paths, type DealerTab } from "../../app/paths";
import { usePageTitle } from "../../app/usePageTitle";
import { PageHeader, type BreadcrumbItem } from "../../ui";

export interface StaffPlaceholderPageProps {
  title: string;
  breadcrumb?: BreadcrumbItem[] | undefined;
}

/** A staff page that a later task builds: its title only, inside the shell. */
export function StaffPlaceholderPage({ title, breadcrumb }: StaffPlaceholderPageProps) {
  usePageTitle(title);
  return <PageHeader title={title} breadcrumb={breadcrumb} />;
}

/** A tab of a dealer's page, until Tasks 10 to 15 build it. */
export function DealerTabPlaceholderPage({ tab }: { tab: DealerTab }) {
  const label = dealerTabs.find((item) => item.tab === tab)?.label ?? tab;
  return (
    <StaffPlaceholderPage
      title={label}
      breadcrumb={[{ label: "Dealers", to: paths.dealers }, { label }]}
    />
  );
}
