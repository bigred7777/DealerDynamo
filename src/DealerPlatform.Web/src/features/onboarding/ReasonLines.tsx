import styles from "./Onboarding.module.css";
import { describeStepError } from "./onboardingReasons";

/** A code's remedy and the codes to give support, under a banner whose title is the code's title. */
export function ReasonLines({ code }: { code: string }) {
  const reason = describeStepError(code);
  return (
    <div className={styles.reasonLines}>
      <p className={styles.line}>{reason.remedy}</p>
      <p className={styles.line}>Code for support: {reason.code}</p>
      {reason.providerCode !== undefined && <p className={styles.line}>Provider's code: {reason.providerCode}</p>}
    </div>
  );
}
