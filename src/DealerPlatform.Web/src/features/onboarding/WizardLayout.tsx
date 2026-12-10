import { useCallback, useEffect, useId, useMemo, useRef, useState, type ReactNode } from "react";
import shared from "../../ui/shared.module.css";
import { ActionStoreContext, type ActionStore, type TaggedOutcome } from "./actionStore";
import styles from "./Onboarding.module.css";
import { describeStepError } from "./onboardingReasons";
import type { StepStatus } from "./onboardingStatus";
import { StatusLabel } from "./StatusLabel";
import type { OnboardingReady } from "./useOnboarding";
import type { ActionOutcome } from "./useProvisioningAction";
import { WizardContext } from "./wizardContext";

/** One step in the rail. */
export interface WizardStep {
  /** The step id (unique in the tab; also `?step=`). */
  id: string;
  /** The unit it belongs to (`unitKey`): announcements and action outcomes are kept per unit and step. */
  unitKey: string;
  title: string;
  status: StepStatus;
}

/** A labelled run of steps in the rail ("Brand: Whole group", "Store: Example North Store"). */
export interface WizardStepGroup {
  label: string;
  steps: readonly WizardStep[];
}

export interface WizardLayoutProps {
  /**
   * The wizard's data, all loaded (`useOnboarding().ready`). Required, so the layout is never shown before the connections are in:
   * statuses then never change on first load, and nothing is announced that did not happen.
   */
  ready: OnboardingReady;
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

const keyOf = (step: WizardStep) => `${step.unitKey}/${step.id}`;
const labelOf = (step: WizardStep) => (step.status.state === "done" && step.status.note === "warn" ? "Done, needs attention" : step.status.words);

function summary(outcome: ActionOutcome<unknown>): string {
  switch (outcome.kind) {
    case "done":
      return outcome.already ? "it was already under way" : "it finished";
    case "unconfirmed":
      return "we could not confirm whether it worked";
    case "busy":
      return "it did not start, because another setup step was running";
    case "stale":
    case "forbidden":
      return "nothing was changed";
    case "refused":
      return outcome.code === undefined ? "it was refused" : describeStepError(outcome.code).title;
  }
}

/**
 * The onboarding wizard's frame: the step rail down the side (each step's number, title and status in words with an icon; the
 * selected one marked `aria-current="step"`) and one step's panel. Choosing a step, in the rail or with Next, is the person's own
 * change: the new step's heading (`data-wizard-heading`) takes focus once shown; choosing the step already shown does nothing. A
 * change that comes from a re-read never moves focus and never remounts the panel; it is said once, politely, through the layout's
 * own announcer ("Register brand: Done."), keyed by unit and step. Changing which units the rail shows (another brand or store)
 * says nothing; neither does a change the person made themselves (their banner or toast says it).
 *
 * The layout also keeps the wizard's action store (`actionStore.ts`): an action's busy state and outcome belong to its own step and
 * unit, survive the person moving between steps, and an outcome that arrives while another step is shown is announced here once and
 * shown on its step, without focus, when the person returns.
 */
export function WizardLayout({ label, groups, current, onSelect, children }: WizardLayoutProps) {
  const groupIdBase = useId();
  const ordered = useMemo(() => groups.flatMap((g) => g.steps), [groups]);
  const panelRef = useRef<HTMLDivElement>(null);
  const pendingFocus = useRef<string | undefined>(undefined);
  // The person's own changes (key → the words the step will read): said by their banner or toast, so not by the rail.
  const [expected, setExpected] = useState<ReadonlyMap<string, string>>(new Map());
  const currentStep = ordered.find((s) => s.id === current);
  const currentKey = currentStep === undefined ? undefined : keyOf(currentStep);
  const currentKeyRef = useRef(currentKey);
  useEffect(() => {
    currentKeyRef.current = currentKey;
  });

  // Status changes, said once each. The seen map is keyed by unit and step, and starts again silently when the units shown change.
  const units = [...new Set(ordered.map((s) => s.unitKey))].join("|");
  const signature = ordered.map((s) => `${keyOf(s)}=${labelOf(s)}`).join("|");
  const [seen, setSeen] = useState<{ units: string; signature: string; words: ReadonlyMap<string, string> }>(() => ({
    units,
    signature,
    words: new Map(ordered.map((s) => [keyOf(s), labelOf(s)])),
  }));
  const [announcement, setAnnouncement] = useState("");
  if (seen.signature !== signature || seen.units !== units) {
    const changed =
      seen.units !== units
        ? []
        : ordered.filter((s) => {
            const before = seen.words.get(keyOf(s));
            return before !== undefined && before !== labelOf(s);
          });
    const said = changed.filter((s) => expected.get(keyOf(s)) !== labelOf(s));
    const consumed = changed.filter((s) => expected.get(keyOf(s)) === labelOf(s));
    if (consumed.length > 0) {
      const rest = new Map(expected);
      for (const s of consumed) rest.delete(keyOf(s));
      setExpected(rest);
    }
    setSeen({ units, signature, words: new Map(ordered.map((s) => [keyOf(s), labelOf(s)])) });
    if (said.length > 0) setAnnouncement(said.map((s) => `${s.title}: ${labelOf(s)}.`).join(" "));
  }

  // The action store.
  const busyKeys = useRef(new Set<string>());
  const serial = useRef(0);
  const [entries, setEntries] = useState<{ busy: ReadonlySet<string>; outcomes: ReadonlyMap<string, TaggedOutcome> }>({
    busy: new Set(),
    outcomes: new Map(),
  });
  const store = useMemo<ActionStore>(
    () => ({
      busy: (key) => entries.busy.has(key),
      outcome: (key) => entries.outcomes.get(key),
      begin: (key) => {
        if (busyKeys.current.has(key)) return false;
        busyKeys.current.add(key);
        const busy = new Set(busyKeys.current);
        setEntries((previous) => {
          const outcomes = new Map(previous.outcomes);
          outcomes.delete(key);
          return { busy, outcomes };
        });
        return true;
      },
      finish: (key, title, outcome) => {
        busyKeys.current.delete(key);
        const busy = new Set(busyKeys.current);
        const onScreen = currentKeyRef.current === key;
        if (outcome !== undefined && !onScreen) setAnnouncement(`${title}: ${summary(outcome)}.`);
        serial.current += 1;
        const next = serial.current;
        setEntries((previous) => {
          const outcomes = new Map(previous.outcomes);
          if (outcome === undefined) outcomes.delete(key);
          else outcomes.set(key, { outcome, serial: next, focus: onScreen });
          return { busy, outcomes };
        });
      },
      shown: (key, shownSerial) => {
        setEntries((previous) => {
          const entry = previous.outcomes.get(key);
          if (entry === undefined || entry.serial !== shownSerial || !entry.focus) return previous;
          const outcomes = new Map(previous.outcomes);
          outcomes.set(key, { ...entry, focus: false });
          return { ...previous, outcomes };
        });
      },
      clear: (key) => {
        setEntries((previous) => {
          if (!previous.outcomes.has(key)) return previous;
          const outcomes = new Map(previous.outcomes);
          outcomes.delete(key);
          return { ...previous, outcomes };
        });
      },
      expectChange: (key, words) => {
        setExpected((previous) => new Map(previous).set(key, words));
      },
    }),
    [entries],
  );

  const select = useCallback(
    (id: string) => {
      if (id === current) return;
      pendingFocus.current = id;
      onSelect(id);
    },
    [current, onSelect],
  );
  const nextOf = useCallback(
    (id: string) => {
      const index = ordered.findIndex((s) => s.id === id);
      return index === -1 ? undefined : ordered[index + 1];
    },
    [ordered],
  );
  const numbers = useMemo(() => new Map(ordered.map((s, index) => [s.id, index + 1])), [ordered]);
  const numberOf = useCallback((id: string) => numbers.get(id), [numbers]);

  useEffect(() => {
    if (pendingFocus.current !== current) return;
    pendingFocus.current = undefined;
    panelRef.current?.querySelector<HTMLElement>("[data-wizard-heading]")?.focus();
  }, [current]);

  const context = useMemo(() => ({ current, nextOf, select, numberOf }), [current, nextOf, select, numberOf]);

  return (
    <WizardContext.Provider value={context}>
      <ActionStoreContext.Provider value={store}>
        <div className={styles.wizard}>
          <nav aria-label={label} className={styles.rail}>
            {groups.map((group, groupIndex) => {
              const labelId = `${groupIdBase}-group-${String(groupIndex)}`;
              return (
                <div key={group.label} className={styles.railGroup}>
                  <p id={labelId} className={styles.railLabel}>
                    {group.label}
                  </p>
                  <ol aria-labelledby={labelId} className={styles.railList}>
                    {group.steps.map((step) => (
                      <li key={keyOf(step)}>
                        <button
                          type="button"
                          className={styles.railButton}
                          aria-current={step.id === current ? "step" : undefined}
                          onClick={() => {
                            select(step.id);
                          }}
                        >
                          <span className={styles.railTitle}>
                            {numbers.get(step.id) ?? 0}. {step.title}
                            <span className={shared.visuallyHidden}>,</span>
                          </span>{" "}
                          <StatusLabel status={step.status} />
                        </button>
                      </li>
                    ))}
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
      </ActionStoreContext.Provider>
    </WizardContext.Provider>
  );
}
