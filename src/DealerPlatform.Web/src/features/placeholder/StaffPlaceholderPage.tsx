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
