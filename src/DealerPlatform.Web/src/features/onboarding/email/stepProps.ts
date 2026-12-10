import type { AccountMode } from "../stepCatalog";
import type { TextingStepProps } from "../texting/stepProps";

export { blockedWords } from "../texting/stepProps";

/** What every email step component is given by the page: as texting's, plus the mode and the dealer's stores. */
export interface EmailStepProps extends TextingStepProps {
  mode: AccountMode;
  /** The dealer's stores by name. */
  stores: readonly { id: string; name: string }[];
}
