import type { ReactNode } from "react";
import { usePageTitle } from "../../../app/usePageTitle";
import { PageHeader } from "../../../ui";
import { zoneName } from "../crmTime";
import { crmWords } from "../crmWords";
import { useCrmArea } from "./useCrmArea";
import styles from "./CrmShell.module.css";

/**
 * A CRM page's header: the h1 and document title, any line the page adds under it (`children`), then the time-zone line (design 5.1:
 * times are in the selected store's zone, labelled when it differs from the viewer's own; a store with no zone says so).
 */
export function CrmPageHeader({ title, children }: { title: string; children?: ReactNode }) {
  usePageTitle(title);
  const { storeHasZone, storeZone, viewerZone } = useCrmArea();
  const storeZoneName = zoneName(storeZone);
  const zoneLine = !storeHasZone ? crmWords.store.noZoneLine : storeZoneName !== zoneName(viewerZone) ? crmWords.store.zoneLine(storeZoneName) : undefined;
  return (
    <div className={styles.pageHeader}>
      <PageHeader title={title} />
      {children}
      {zoneLine !== undefined && <p className={styles.zoneLine}>{zoneLine}</p>}
    </div>
  );
}
