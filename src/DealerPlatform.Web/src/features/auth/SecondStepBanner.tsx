import { Link } from "react-router";
import { Banner } from "../../ui";
import type { SecondStepProblem } from "./secondStep";
import { paths } from "../../app/paths";

/** The banner for a refused second step (code or recovery code). */
export function SecondStepBanner({ problem }: { problem: SecondStepProblem }) {
  if (problem.kind === "timedOut") {
    return (
      <Banner key={problem.id} tone="bad" title="Your sign-in took too long.">
        For your safety the code must be entered within 5 minutes of the password. <Link to={paths.signIn}>Start again</Link>
      </Banner>
    );
  }
  return <Banner key={problem.id} tone="bad" title={problem.title} />;
}
