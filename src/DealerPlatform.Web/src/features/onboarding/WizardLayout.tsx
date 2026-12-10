import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import shared from "../../ui/shared.module.css";
import styles from "./Onboarding.module.css";
import type { StepStatus } from "./onboardingStatus";
import { StatusLabel } from "./StatusLabel";
import { WizardContext } from "./wizardContext";

/** One step in the rail. */
export interface WizardStep {
  id: string;
  title: string;
  status: StepStatus;
}

/** A labelled run of steps in the rail ("Brand: Whole group", "Store: Example North Store"). */
export interface WizardStepGroup {
  label: string;
  steps: readonly WizardStep[];
}

export interface WizardLayoutProps {
  /** The rail's name, for the navigation landmark ("Texting setup steps"). */
  label: string;
  groups: readonly WizardStepGroup[];
  /** The selected step's id (the caller keeps it in the address). */
  current: string;
  /** The person chose a step (in the rail, or with Next): the caller selects it. */
  onSelect: (id: string) => void;
  /** The selected step's panel (a `StepPanel`). */
  children: ReactNode;
}

/**
 * The onboarding wizard's frame: the step rail down the side (each step's number, title and status in words with an icon; the
 * selected one marked `aria-current="step"`) and one step's panel. Choosing a step, in the rail or with Next, is the person's own
 * change: the new step's heading (`data-wizard-heading`) takes focus once shown. A change that comes from a re-read (a status
 * moving on) never moves focus and never remounts the panel; it is said once, politely, through the layout's own announcer
 * ("Register brand: Done"). The panel stays mounted while its step is selected, so typed input survives polling.
 */
export function WizardLayout({ label, groups, current, onSelect, children }: WizardLayoutProps) {
  const ordered = useMemo(() => groups.flatMap((g) => g.steps), [groups]);
  const panelRef = useRef<HTMLDivElement>(null);
  const pendingFocus = useRef<string | undefined>(undefined);

  // Status changes, said once each: compare with the statuses last seen (a step not seen before is not a change).
  const signature = ordered.map((s) => `${s.id}=${s.status.state}:${s.status.note ?? ""}`).join("|");
  const [seen, setSeen] = useState<{ signature: string; words: ReadonlyMap<string, string> }>(() => ({
    signature,
    words: new Map(ordered.map((s) => [s.id, labelOf(s)])),
  }));
  const [announcement, setAnnouncement] = useState("");
  if (seen.signature !== signature) {
    const changed = ordered.filter((s) => {
      const before = seen.words.get(s.id);
      return before !== undefined && before !== labelOf(s);
    });
    setSeen({ signature, words: new Map(ordered.map((s) => [s.id, labelOf(s)])) });
    if (changed.length > 0) setAnnouncement(changed.map((s) => `${s.title}: ${labelOf(s)}.`).join(" "));
  }

  const select = useCallback(
    (id: string) => {
      pendingFocus.current = id;
      onSelect(id);
    },
    [onSelect],
  );
  const nextOf = useCallback(
    (id: string) => {
      const index = ordered.findIndex((s) => s.id === id);
      return index === -1 ? undefined : ordered[index + 1];
    },
    [ordered],
  );

  useEffect(() => {
    if (pendingFocus.current !== current) return;
    pendingFocus.current = undefined;
    panelRef.current?.querySelector<HTMLElement>("[data-wizard-heading]")?.focus();
  }, [current]);

  const numbers = useMemo(() => new Map(ordered.map((s, index) => [s.id, index + 1])), [ordered]);
  const numberOf = useCallback((id: string) => numbers.get(id), [numbers]);
  const context = useMemo(() => ({ current, nextOf, select, numberOf }), [current, nextOf, select, numberOf]);

  return (
    <WizardContext.Provider value={context}>
      <div className={styles.wizard}>
        <nav aria-label={label} className={styles.rail}>
          {groups.map((group, groupIndex) => {
            const labelId = `wizard-group-${String(groupIndex)}`;
            return (
              <div key={group.label} className={styles.railGroup}>
                <p id={labelId} className={styles.railLabel}>
                  {group.label}
                </p>
                <ol aria-labelledby={labelId} className={styles.railList}>
                  {group.steps.map((step) => {
                    const number = numbers.get(step.id) ?? 0;
                    return (
                      <li key={step.id}>
                        <button
                          type="button"
                          className={styles.railButton}
                          aria-current={step.id === current ? "step" : undefined}
                          onClick={() => {
                            select(step.id);
                          }}
                        >
                          <span className={styles.railTitle}>
                            {number}. {step.title}
                            <span className={shared.visuallyHidden}>,</span>
                          </span>{" "}
                          <StatusLabel status={step.status} />
                        </button>
                      </li>
                    );
                  })}
                </ol>
              </div>
            );
          })}
        </nav>
        <div ref={panelRef}>{children}</div>
        <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden} data-testid="wizard-announcer">
          {announcement}
        </span>
      </div>
    </WizardContext.Provider>
  );
}

function labelOf(step: WizardStep): string {
  return step.status.state === "done" && step.status.note === "warn" ? "Done, needs attention" : step.status.words;
}
