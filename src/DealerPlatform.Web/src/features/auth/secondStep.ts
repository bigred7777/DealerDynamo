import { isProblem, type Outcome } from "./request";
import { endSecondStep } from "./signInFlow";

/** The code as the person may type it ("123 456", "123-456"), as the API compares it. */
export function normaliseCode(code: string): string {
  return code.replace(/[\s-]/g, "");
}

export type SecondStepProblem = { id: number; kind: "message"; title: string } | { id: number; kind: "timedOut" };

/**
 * What a refused second step means for the page. A 401 `unauthenticated` is the server saying the password step is no longer
 * waiting (it lasts 5 minutes): the sign-in has to start again.
 */
export function secondStepProblem(
  result: Extract<Outcome<unknown>, { ok: false }>,
  wrongCode: string,
  previous: SecondStepProblem | undefined,
): SecondStepProblem {
  const id = (previous?.id ?? 0) + 1;
  if (isProblem(result.error, "unauthenticated")) {
    endSecondStep();
    return { id, kind: "timedOut" };
  }
  if (isProblem(result.error, "invalid-code")) return { id, kind: "message", title: wrongCode };
  if (isProblem(result.error, "account-locked")) {
    return { id, kind: "message", title: "There have been too many wrong codes, so the account is locked for now. Try again later." };
  }
  return { id, kind: "message", title: result.message };
}
