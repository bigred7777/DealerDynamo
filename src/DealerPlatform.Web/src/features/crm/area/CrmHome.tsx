import { Navigate } from "react-router";
import { paths } from "../../../app/paths";
import { MyDayPage } from "../myday/MyDayPage";
import { crmPageRules } from "./crmPages";
import { useCrmArea } from "./useCrmArea";

/**
 * `/crm`: My day for a person who holds `lead.read` at the selected store; otherwise Customers. Decided again whenever the store
 * changes, so the page never stays on what the menu no longer offers. There is no third case: the selected store is always one of the
 * person's CRM stores (`lead.read` or `customer.read` there), so without `lead.read` there the person holds `customer.read` there.
 */
export function CrmHome() {
  const area = useCrmArea();
  if (crmPageRules.myDay(area)) return <MyDayPage />;
  return <Navigate to={paths.crm.customers} replace />;
}
