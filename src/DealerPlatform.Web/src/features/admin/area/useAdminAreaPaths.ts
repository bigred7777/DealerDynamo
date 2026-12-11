import { paths, type AdminAreaPaths } from "../../../app/paths";
import { useAdminArea } from "./AdminAreaContext";

/**
 * The addresses of the area on screen: `paths.admin` for the dealer, `paths.viewAs(tenantId)` for staff viewing as them. Area pages
 * build every link with this, never with `paths.admin` directly, so the same page works in both.
 */
export function useAdminAreaPaths(): AdminAreaPaths {
  const { mode, tenantId } = useAdminArea();
  return mode === "dealer" ? paths.admin : paths.viewAs(tenantId);
}
