import { useCallback, useEffect, useId, useMemo, useRef, useState, type ReactNode } from "react";
import shared from "../../ui/shared.module.css";
import { useOptionalActionStore } from "./actionStore";
import styles from "./Onboarding.module.css";
import type { StepStatus } from "./onboardingStatus";
import { StatusLabel } from "./StatusLabel";
import { unitKey } from "./onboardingModel";
import type { AccountMode } from "./stepCatalog";
import type { OnboardingTrack } from "./types";
import type { OnboardingReady } from "./useOnboarding";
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
  /**
   * The person chose a step of a unit the rail does not show (a "Go to" button for a step the server says to finish first, in the
   * store's own brand while the rail shows another): the caller shows that unit and selects the step. Without it, such a button is
   * not offered.
   */
  onSelectUnit?: ((track: OnboardingTrack, rooftopId: string | null, stepId: string) => void) | undefined;
  /** How the channel is set up (default managed): which catalog entries name a step the server refers to. */
  mode?: AccountMode | undefined;
  /** The selected step's panel (a `StepPanel`). */
  children: ReactNode;
}

const keyOf = (step: WizardStep) => `${step.unitKey}/${step.id}`;
const labelOf = (step: WizardStep) => (step.status.state === "done" && step.status.note === "warn" ? "Done, needs attention" : step.status.words);

/**
 * The onboarding wizard's frame: the step rail down the side (each step's number, title and status in words with an icon; the
 * selected one marked `aria-current="step"`) and one step's panel. Choosing a step, in the rail or with Next, is the person's own
 * change: the new step's heading (`data-wizard-heading`) takes focus once shown; choosing the step already shown does nothing. A
 * change that comes from a re-read never moves focus and never remounts the panel; it is said once, politely, through the layout's
 * own announcer ("Register brand: Done."), keyed by unit and step. Changing which units the rail shows (another brand or store)
 * says nothing; neither does a change the person made themselves (their banner or toast says it).
 *
 * The action store (`actionStore.ts`) is kept by `OnboardingActionsProvider` in the dealer's page; the layout lends it the step on
 * screen, its announcer and the rail. An action's busy state and outcome belong to its own step and unit, survive the person moving
 * between steps and tabs, and an outcome that arrives while another step is shown is announced here once and shown on its step,
 * without focus, when the person returns.
 */
export function WizardLayout({ ready, label, groups, current, onSelect, onSelectUnit, mode = "managed", children }: WizardLayoutProps) {
  const groupIdBase = useId();
  const ordered = useMemo(() => groups.flatMap((g) => g.steps), [groups]);
  const panelRef = useRef<HTMLDivElement>(null);
  const pendingFocus = useRef<string | undefined>(undefined);
  // The person's own changes (key → the words the step will read, and the read they were expected after): said by their banner or
  // toast, so not by the rail. Each is dropped once a later read has landed (whether or not it showed the change), and all of them
  // when the units shown change.
  const [expected, setExpected] = useState<ReadonlyMap<string, { words: string; serial: number }>>(new Map());
  const currentStep = ordered.find((s) => s.id === current);
  const currentKey = currentStep === undefined ? undefined : keyOf(currentStep);
  const currentKeyRef = useRef(currentKey);
  useEffect(() => {
    currentKeyRef.current = currentKey;
  });

  // Status changes, said once each. The seen map is keyed by unit and step, and starts again silently when the units shown change.
  const units = [...new Set(ordered.map((s) => s.unitKey))].join("|");
  const signature = ordered.map((s) => `${keyOf(s)}=${labelOf(s)}`).join("|");
  const [seen, setSeen] = useState<{ units: string; signature: string; serial: number; words: ReadonlyMap<string, string> }>(() => ({
    units,
    signature,
    serial: ready.readSerial,
    words: new Map(ordered.map((s) => [keyOf(s), labelOf(s)])),
  }));
  const [announcement, setAnnouncement] = useState("");
  if (seen.signature !== signature || seen.units !== units || seen.serial !== ready.readSerial) {
    const changed =
      seen.units !== units
        ? []
        : ordered.filter((s) => {
            const before = seen.words.get(keyOf(s));
            return before !== undefined && before !== labelOf(s);
          });
    const said = changed.filter((s) => expected.get(keyOf(s))?.words !== labelOf(s));
    const consumed = new Set(changed.filter((s) => expected.get(keyOf(s))?.words === labelOf(s)).map(keyOf));
    const rest =
      seen.units !== units
        ? new Map<string, { words: string; serial: number }>()
        : new Map([...expected].filter(([key, entry]) => !consumed.has(key) && entry.serial >= ready.readSerial));
    if (rest.size !== expected.size) setExpected(rest);
    setSeen({ units, signature, serial: ready.readSerial, words: new Map(ordered.map((s) => [keyOf(s), labelOf(s)])) });
    if (said.length > 0) setAnnouncement(said.map((s) => `${s.title}: ${labelOf(s)}.`).join(" "));
  }

  // Lend the dealer's action store this wizard's current step, announcer and rail.
  const store = useOptionalActionStore();
  const readSerialRef = useRef(ready.readSerial);
  useEffect(() => {
    readSerialRef.current = ready.readSerial;
  });
  useEffect(
    () =>
      store?.attach({
        currentKey: () => currentKeyRef.current,
        announce: setAnnouncement,
        expectChange: (key, words) => {
          setExpected((previous) => new Map(previous).set(key, { words, serial: readSerialRef.current }));
        },
      }),
    [store],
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
  const inRail = useCallback((track: OnboardingTrack, rooftopId: string | null, id: string) => ordered.some((s) => s.id === id && s.unitKey === unitKey(track, rooftopId)), [ordered]);
  const canSelectStep = useCallback(
    (track: OnboardingTrack, rooftopId: string | null, id: string) => inRail(track, rooftopId, id) || onSelectUnit !== undefined,
    [inRail, onSelectUnit],
  );
  const selectStep = useCallback(
    (track: OnboardingTrack, rooftopId: string | null, id: string) => {
      if (inRail(track, rooftopId, id)) {
        select(id);
        return;
      }
      if (onSelectUnit === undefined) return;
      pendingFocus.current = id;
      onSelectUnit(track, rooftopId, id);
    },
    [inRail, select, onSelectUnit],
  );
  const numbers = useMemo(() => new Map(ordered.map((s, index) => [s.id, index + 1])), [ordered]);
  const numberOf = useCallback((id: string) => numbers.get(id), [numbers]);

  useEffect(() => {
    if (pendingFocus.current !== current) return;
    pendingFocus.current = undefined;
    panelRef.current?.querySelector<HTMLElement>("[data-wizard-heading]")?.focus();
  }, [current, currentKey]);

  const tracks = ready.tracks;
  const readSerial = ready.readSerial;
  const context = useMemo(
    () => ({ current, nextOf, select, numberOf, tracks, readSerial, canSelectStep, selectStep, mode }),
    [current, nextOf, select, numberOf, tracks, readSerial, canSelectStep, selectStep, mode],
  );

  return (
    <WizardContext.Provider value={context}>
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
    </WizardContext.Provider>
  );
}
