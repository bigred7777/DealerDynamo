import { ApiError, NetworkError } from "../../api/problem";
import { ErrorState } from "../../ui";

export interface ReadFailedProps {
  /** What could not be loaded, as the heading: "Your contract limits could not be loaded". */
  title: string;
  error: unknown;
  onRetry: () => void;
  headingLevel?: 2 | 3;
}

/**
 * A read of an area page failed: the access wording for a refusal (the shell explains a lost right), else the error with "Try again"
 * when trying again can help (a server error or no answer, not another 4xx).
 */
export function ReadFailed({ title, error, onRetry, headingLevel = 2 }: ReadFailedProps) {
  if (error instanceof ApiError && error.status === 403) {
    return (
      <ErrorState
        headingLevel={headingLevel}
        title="You do not have access to this right now"
        detail="If you think you should, ask the person who manages your account."
      />
    );
  }
  const detail = error instanceof ApiError || error instanceof NetworkError ? error.message : "Something went wrong. Try again.";
  const retry = !(error instanceof ApiError && error.status < 500);
  return <ErrorState headingLevel={headingLevel} title={title} detail={detail} onRetry={retry ? onRetry : undefined} />;
}
