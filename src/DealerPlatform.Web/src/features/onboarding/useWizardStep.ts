import { useCallback, useEffect } from "react";
import { useSearchParams } from "react-router";
import { wizardParams } from "../../app/paths";

/**
 * The selected wizard step, kept in the address (`?step=`, see `paths.dealerTexting` and `WizardView`). A step id the tab does not
 * offer (`ids`) is ignored. With no valid step in the address, `fallback` (normally the first step that is not done) is selected and
 * written into the address in place (no history entry), once known, so that later status changes from polling never move the
 * selection. `select(id)` adds a history entry and keeps the address's other parameters; selecting the step already shown does nothing.
 */
export function useWizardStep(ids: readonly string[], fallback: string | undefined) {
  const [searchParams, setSearchParams] = useSearchParams();
  const asked = searchParams.get(wizardParams.step);
  const valid = asked !== null && ids.includes(asked) ? asked : undefined;
  const current = valid ?? fallback ?? ids[0];

  useEffect(() => {
    if (valid !== undefined || fallback === undefined) return;
    setSearchParams(
      (previous) => {
        const next = new URLSearchParams(previous);
        next.set(wizardParams.step, fallback);
        return next;
      },
      { replace: true },
    );
  }, [valid, fallback, setSearchParams]);

  const select = useCallback(
    (id: string) => {
      if (id === current) return;
      setSearchParams((previous) => {
        const next = new URLSearchParams(previous);
        next.set(wizardParams.step, id);
        return next;
      });
    },
    [current, setSearchParams],
  );

  return { current, select };
}
