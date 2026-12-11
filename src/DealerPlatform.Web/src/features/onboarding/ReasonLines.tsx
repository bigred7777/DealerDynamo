import styles from "./Onboarding.module.css";
import { useStepError } from "./reasonChannel";

/**
 * A code's remedy and the codes to give support, under a banner whose title is the code's title. `codes={false}` leaves the codes out,
 * for a banner shown under another that already gives them.
 */
export function ReasonLines({ code, codes = true }: { code: string; codes?: boolean }) {
  const reason = useStepError()(code);
  return (
    <div className={styles.reasonLines}>
      <p className={styles.line}>{reason.remedy}</p>
      {codes && <p className={styles.line}>Code for support: {reason.code}</p>}
      {codes && reason.providerCode !== undefined && <p className={styles.line}>Provider's code: {reason.providerCode}</p>}
    </div>
  );
}
