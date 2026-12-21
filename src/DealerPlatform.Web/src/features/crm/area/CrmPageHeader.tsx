import type { ReactNode } from "react";
import { usePageTitle } from "../../../app/usePageTitle";
import { PageHeader } from "../../../ui";
import { cx } from "../../../ui/cx";
import { zoneName } from "../crmTime";
import { crmWords } from "../crmWords";
import { useCrmArea } from "./useCrmArea";
import styles from "./CrmShell.module.css";

export interface CrmPageHeaderProps {
  /** The h1. */
  title: string;
  /** The document title, when it must differ from the h1: a customer's page is titled "Customer", never with the customer's name. */
  documentTitle?: string | undefined;
  /** Default true. False on pages that show no times (the Customers list, New customer). */
  showZoneLine?: boolean | undefined;
  /**
   * Name the selected store's zone even when it is the viewer's own (Tasks, whose times come from stores in more than one zone, Task 15
   * review m4). Default false: the line shows only when the zones differ.
   */
  alwaysNameZone?: boolean | undefined;
  /** Buttons or links for the page, beside the h1. */
  actions?: ReactNode;
  /** A class of the page's own for the header (for example long names that must wrap). */
  className?: string | undefined;
  children?: ReactNode;
}

/**
 * A CRM page's header: the h1 and document title, any line the page adds under it (`children`), then the time-zone line (design 5.1:
 * times are in the selected store's zone, labelled when it differs from the viewer's own; a store with no zone says so).
 */
export function CrmPageHeader({ title, documentTitle, showZoneLine = true, alwaysNameZone = false, actions, className, children }: CrmPageHeaderProps) {
  usePageTitle(documentTitle ?? title);
  const { store, storeHasZone, storeZone, viewerZone } = useCrmArea();
  const storeZoneName = zoneName(storeZone);
  const zoneLine = !showZoneLine
    ? undefined
    : !storeHasZone
      ? crmWords.store.noZoneLine
      : alwaysNameZone
        ? crmWords.store.zoneLineOf(storeZoneName, store.name)
        : storeZoneName !== zoneName(viewerZone)
          ? crmWords.store.zoneLine(storeZoneName)
          : undefined;
  return (
    <div className={cx(styles.pageHeader, className)}>
      <PageHeader title={title} actions={actions} />
      {children}
      {zoneLine !== undefined && <p className={styles.zoneLine}>{zoneLine}</p>}
    </div>
  );
}
