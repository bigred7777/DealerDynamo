import { Banner } from "../../../../ui";
import styles from "../../Onboarding.module.css";
import { useStepError } from "../../reasonChannel";
import { ReasonLines } from "../../ReasonLines";
import type { OnboardingTrack } from "../../types";
import type { Drift } from "./drift";
import { useWizard } from "../../wizardContext";

/**
 * The drift banners on a bring-your-own wizard (inside `WizardLayout`): each names the step it shows on, says the guide's words, and
 * offers the repair step (of the group's unit of `track`: texting's brand, or email's group). The button only opens that step
 * (focus goes to its heading); it never runs anything by itself.
 */
export function DriftBanners({ drifts, track = "SmsBrand" }: { drifts: readonly Drift[]; track?: OnboardingTrack | undefined }) {
  const describeStepError = useStepError();
  const wizard = useWizard();
  if (drifts.length === 0) return null;
  return (
    <div className={styles.inputs}>
      {drifts.map((drift) => {
        const words = describeStepError(drift.code);
        const repair = drift.repairStep;
        return (
          <Banner
            key={drift.code}
            tone={drift.tone}
            live={false}
            title={`${drift.stepTitle}: ${words.title}`}
            action={
              repair !== undefined && wizard !== undefined && wizard.current !== repair.id && wizard.canSelectStep(track, null, repair.id)
                ? {
                    label: repair.label,
                    onClick: () => {
                      wizard.selectStep(track, null, repair.id);
                    },
                  }
                : undefined
            }
          >
            <ReasonLines code={drift.code} />
            {drift.repair !== undefined && <p className={styles.line}>{drift.repair}</p>}
          </Banner>
        );
      })}
    </div>
  );
}
