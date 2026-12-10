import type { NewPasswordProblem } from "./NewPasswordForm";
import { isProblem, type Outcome } from "./request";

/** The banner for a refused new password: the rules it missed (`password-rejected` lists them), or the general wording. */
export function passwordProblem(result: Extract<Outcome<unknown>, { ok: false }>, previous: NewPasswordProblem | undefined): NewPasswordProblem {
  const id = (previous?.id ?? 0) + 1;
  if (isProblem(result.error, "password-rejected")) {
    return { id, title: "Choose a different password. This one does not meet these rules:", messages: result.error?.messages };
  }
  return { id, title: result.message };
}
