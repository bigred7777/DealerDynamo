import { Tabs as RadixTabs } from "radix-ui";
import { useState, type ReactNode } from "react";
import styles from "./Tabs.module.css";

export interface TabItem {
  /** Unique among the tabs, and made of letters, digits and "-" only: element ids are built from it. */
  id: string;
  /** The tab's words; also names its panel. */
  title: string;
  content: ReactNode;
}

export interface TabsProps {
  /** Names the tab list, for example "Customer". */
  label: string;
  tabs: readonly TabItem[];
  /** The selected tab's id, for tabs the caller controls. Leave it out to start on the first tab and let the tabs keep their own. */
  value?: string | undefined;
  /** Called with the id of the tab the person selects. Controlled tabs change only when `value` does. */
  onValueChange?: ((id: string) => void) | undefined;
}

/**
 * Tabs on Radix Tabs, following the WAI-ARIA tabs pattern with manual activation: the arrow keys (wrapping), Home and End move focus
 * between the tabs, and Enter or Space (or a click) selects the focused one; Tab moves from the selected tab into its panel.
 *
 * A panel is mounted when it is first selected and then kept, hidden, while another tab is shown: what the person typed in it stays,
 * and its reads are not made again. Panels never selected are empty. Nothing about the tabs goes in the address.
 */
export function Tabs({ label, tabs, value, onValueChange }: TabsProps) {
  const [own, setOwn] = useState(() => tabs[0]?.id ?? "");
  const selected = value ?? own;
  const [visited, setVisited] = useState<ReadonlySet<string>>(() => new Set([selected]));
  // Following the selection during render (the accepted pattern): a tab once shown stays mounted.
  if (!visited.has(selected)) setVisited(new Set([...visited, selected]));

  const change = (id: string) => {
    if (value === undefined) setOwn(id);
    onValueChange?.(id);
  };

  return (
    <RadixTabs.Root value={selected} onValueChange={change} activationMode="manual" className={styles.tabs}>
      <RadixTabs.List aria-label={label} className={styles.list}>
        {tabs.map((tab) => (
          <RadixTabs.Trigger key={tab.id} value={tab.id} className={styles.tab}>
            {tab.title}
          </RadixTabs.Trigger>
        ))}
      </RadixTabs.List>
      {tabs.map((tab) =>
        visited.has(tab.id) ? (
          // Kept mounted: Radix shows a force-mounted panel, so it is hidden here when another tab is selected.
          <RadixTabs.Content key={tab.id} value={tab.id} forceMount hidden={tab.id !== selected} className={styles.panel}>
            {tab.content}
          </RadixTabs.Content>
        ) : (
          // Not shown yet: Radix renders the panel empty and hidden, so every tab's aria-controls names an element.
          <RadixTabs.Content key={tab.id} value={tab.id} className={styles.panel}>
            {tab.content}
          </RadixTabs.Content>
        ),
      )}
    </RadixTabs.Root>
  );
}
