import { Tabs as RadixTabs } from "radix-ui";
import type { ReactNode } from "react";
import styles from "./Tabs.module.css";

export interface TabItem {
  /**
   * Unique within the tabs; what value and onValueChange use. Letters, digits and hyphens only: Radix builds element ids from it
   * (for aria-controls and aria-labelledby). Any other value throws in development.
   */
  value: string;
  label: string;
  content: ReactNode;
}

export interface TabsProps {
  /** Names the tab list, for example "Onboarding areas". */
  label: string;
  items: TabItem[];
  /** Uncontrolled start tab; default the first item. */
  defaultValue?: string | undefined;
  /** Controlled selected tab, for tabs driven by the route: pass it with onValueChange. */
  value?: string | undefined;
  onValueChange?: ((value: string) => void) | undefined;
}

/**
 * Radix Tabs: arrow keys move between tabs and select them, Home and End go to the ends, Tab moves into the panel.
 * Controlled when `value` is given.
 */
const validValue = /^[A-Za-z0-9-]+$/;

export function Tabs({ label, items, defaultValue, value, onValueChange }: TabsProps) {
  if (import.meta.env.DEV) {
    for (const item of items) {
      if (!validValue.test(item.value)) {
        throw new Error(`Tab value ${JSON.stringify(item.value)} must use letters, digits and hyphens only (it becomes an element id).`);
      }
    }
  }
  const rootProps =
    value === undefined
      ? { defaultValue: defaultValue ?? items[0]?.value ?? "" }
      : { value };
  return (
    <RadixTabs.Root {...rootProps} {...(onValueChange === undefined ? {} : { onValueChange })} className={styles.tabs}>
      <RadixTabs.List aria-label={label} className={styles.list}>
        {items.map((item) => (
          <RadixTabs.Trigger key={item.value} value={item.value} className={styles.trigger}>
            {item.label}
          </RadixTabs.Trigger>
        ))}
      </RadixTabs.List>
      {items.map((item) => (
        <RadixTabs.Content key={item.value} value={item.value} className={styles.panel}>
          {item.content}
        </RadixTabs.Content>
      ))}
    </RadixTabs.Root>
  );
}
