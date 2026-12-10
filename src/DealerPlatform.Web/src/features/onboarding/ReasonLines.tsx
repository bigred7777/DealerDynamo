import styles from "./Onboarding.module.css";
import { useStepError } from "./reasonChannel";

/** A code's remedy and the codes to give support, under a banner whose title is the code's title. */
export function ReasonLines({ code }: { code: string }) {
  const reason = useStepError()(code);
  return (
    <div className={styles.reasonLines}>
      <p className={styles.line}>{reason.remedy}</p>
      <p className={styles.line}>Code for support: {reason.code}</p>
      {reason.providerCode !== undefined && <p className={styles.line}>Provider's code: {reason.providerCode}</p>}
    </div>
  );
}
