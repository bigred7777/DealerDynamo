import { Outlet } from "react-router";
import { NotFoundPage } from "../../../app/NotFoundPage";
import { crmPageRules, type CrmPageName } from "./crmPages";
import { useCrmArea } from "./useCrmArea";

export interface CrmPageGuardProps {
  /** The page whose rule (`crmPageRules`) decides, at the store selected now. */
  page: CrmPageName;
}

/**
 * A layout route around a CRM page's routes: the page when the person may use it (the same rule as its menu entry), else the area's
 * not-found page, never a page whose reads answer 403 (design 2). Decided again when the store changes. The not-found page does not
 * say whether the page exists for others.
 */
export function CrmPageGuard({ page }: CrmPageGuardProps) {
  const area = useCrmArea();
  return crmPageRules[page](area) ? <Outlet /> : <NotFoundPage />;
}
