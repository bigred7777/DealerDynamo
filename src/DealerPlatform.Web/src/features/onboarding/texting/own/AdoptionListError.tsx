import { useQueryClient } from "@tanstack/react-query";
import { useEffect } from "react";
import { ApiError, reasonCodeOf } from "../../../../api/problem";
import { Banner } from "../../../../ui";
import styles from "../../Onboarding.module.css";
import { describeStepError } from "../../onboardingReasons";
import { ReasonLines } from "../../ReasonLines";
import { connectionsKey } from "../../useOnboarding";
import { useWizard } from "../../wizardContext";

/**
 * Why the dealer's messaging services could not be read (`listSmsAdoptionCandidates`), shared by Choose messaging service and Choose
 * number. Twilio refusing the stored keys (`twilio-auth-failed`): the server marked the connection, so the connections are read again,
 * and the person is pointed to the Keys step. Other codes: their words and remedy. No code (no answer, or a 5xx without one): nothing
 * changed, load again.
 */
export function AdoptionListError({ tenantId, error }: { tenantId: string; error: unknown }) {
  const queryClient = useQueryClient();
  const wizard = useWizard();
  const code = error instanceof ApiError ? reasonCodeOf(error) : undefined;
  const keysRefused = code === "twilio-auth-failed";
  useEffect(() => {
    if (keysRefused) void queryClient.invalidateQueries({ queryKey: connectionsKey(tenantId) });
  }, [keysRefused, queryClient, tenantId]);
  return (
    <div className={styles.bannerWrap}>
      {keysRefused ? (
        <Banner
          tone="bad"
          title="Twilio no longer accepts the dealer's keys, so the list could not be read."
          action={
            wizard?.canSelectStep("SmsBrand", null, "own-keys") === true
              ? {
                  label: "Go to Keys",
                  onClick: () => {
                    wizard.selectStep("SmsBrand", null, "own-keys");
                  },
                }
              : undefined
          }
        >
          <p className={styles.line}>Texting through this account stops until working keys are entered in the Keys step.</p>
        </Banner>
      ) : code !== undefined ? (
        <Banner tone="bad" title={describeStepError(code).title}>
          <ReasonLines code={code} />
        </Banner>
      ) : (
        <Banner tone="bad" title="The dealer's messaging services could not be read.">
          <p className={styles.line}>Nothing was changed. Try loading the list again.</p>
        </Banner>
      )}
    </div>
  );
}
