import { Navigate } from "react-router";
import { paths } from "../../../app/paths";
import { MyDayPage } from "../myday/MyDayPage";
import { useCrmArea } from "./useCrmArea";

/**
 * `/crm`: My day for a person who holds `lead.read` at the selected store; otherwise Customers (`customer.read` somewhere), else Tasks
 * (`lead.read` elsewhere without `customer.read`). Decided again whenever the store changes, so the page never stays on what the menu
 * no longer offers.
 */
export function CrmHome() {
  const area = useCrmArea();
  if (area.can("lead.read")) return <MyDayPage />;
  return <Navigate to={area.canAnywhere("customer.read") ? paths.crm.customers : paths.crm.tasks} replace />;
}
