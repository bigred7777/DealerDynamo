import { useOutletContext } from "react-router";

/** What `AdminShell` hands the area's pages through the outlet. */
export interface AdminPageContext {
  /**
   * The viewer's local today, kept current past midnight (`useViewerToday` in the shell). Use it for anything that depends on the
   * day (a trial end). Tests fix it through `<AdminShell today={...} />`. Never read the clock in a page.
   */
  today: Date;
}

/** Inside a page of the area: `{ today }`. */
export function useAdminPage(): AdminPageContext {
  return useOutletContext<AdminPageContext>();
}
