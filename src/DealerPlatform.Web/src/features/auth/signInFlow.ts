/**
 * Whether a sign-in started on this page is waiting for its second step (an authenticator or recovery code). Kept in module
 * memory only: a reload or a link straight to the second step finds no step and goes back to the password page. Holds no secret;
 * the password is never kept once the first step succeeds.
 */
let secondStepPending = false;

export function startSecondStep(): void {
  secondStepPending = true;
}

export function hasSecondStep(): boolean {
  return secondStepPending;
}

export function endSecondStep(): void {
  secondStepPending = false;
}
