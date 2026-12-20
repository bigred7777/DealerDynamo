import { MenuLink } from "../../../app/ConsoleFrame";
import { crmAccessOf } from "../../../app/crmAccess";
import { paths } from "../../../app/paths";
import { useAuth } from "../../../app/useAuth";
import { crmWords } from "../crmWords";

/**
 * The administration menu's way into the CRM area (filled into `AdminShell`'s `crmEntry` slot by the route table, dealer mode only):
 * its own list item with "CRM", or nothing at all for an administrator with no CRM permission (no empty list item).
 */
export function CrmEntry() {
  const { user } = useAuth();
  if (user === undefined || crmAccessOf(user) === "none") return null;
  return (
    <li>
      <MenuLink to={paths.crm.home}>{crmWords.menu.crmEntry}</MenuLink>
    </li>
  );
}
