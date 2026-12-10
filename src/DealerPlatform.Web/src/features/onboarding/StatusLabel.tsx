import { Pill, type Tone } from "../../ui";
import type { StepState, StepStatus } from "./onboardingStatus";

const tones: Readonly<Record<StepState, Tone>> = {
  notStarted: "neutral",
  inProgress: "info",
  waiting: "info",
  needsAttention: "warn",
  failed: "bad",
  done: "good",
};

/** A small mark beside the words, never on its own: the words carry the meaning. */
const icons: Readonly<Record<StepState, string>> = {
  notStarted: "○",
  inProgress: "↻",
  waiting: "◷",
  needsAttention: "!",
  failed: "✕",
  done: "✓",
};

/** A step's status in words with an icon. A Done step with a warning says so in words too. */
export function StatusLabel({ status }: { status: StepStatus }) {
  const warning = status.state === "done" && status.note === "warn";
  return (
    <Pill tone={warning ? "warn" : tones[status.state]}>
      <span aria-hidden="true">{icons[status.state]} </span>
      {warning ? "Done, needs attention" : status.words}
    </Pill>
  );
}
