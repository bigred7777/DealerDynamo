import { useAuth } from "../app/useAuth";

/** A test-only button that reads who is signed in again (as the app does after a refusal), to change the person in place. */
export function ReadMeAgain() {
  const auth = useAuth();
  return (
    <button
      type="button"
      onClick={() => {
        void auth.refresh();
      }}
    >
      Test: read who I am again
    </button>
  );
}
