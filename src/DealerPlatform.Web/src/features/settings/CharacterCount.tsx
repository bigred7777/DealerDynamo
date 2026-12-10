import { useState } from "react";
import shared from "../../ui/shared.module.css";
import styles from "./SettingsPage.module.css";

/** Characters left at which the count is shown and announced (politely, once per step, not on every keystroke). */
function countStep(left: number): number | undefined {
  if (left < 0) return -1;
  if (left === 0) return 0;
  if (left <= 10) return 10;
  if (left <= 25) return 25;
  if (left <= 50) return 50;
  return undefined;
}

function countAnnouncement(left: number): string {
  if (left === -1) return "1 character too many";
  if (left < 0) return `${String(-left)} characters too many`;
  return left === 1 ? "1 character left" : `${String(left)} characters left`;
}

export interface CharacterCountProps {
  /** The text as typed; measured after trimming, as the server measures. */
  value: string;
  max: number;
}

/**
 * "480 of 500 characters", shown once 50 or fewer characters are left (and in bold words when over), with a polite announcement at
 * 50, 25, 10 and 0 left and when over. Nothing is cut off: the field's own rule says what is wrong on Save.
 */
export function CharacterCount({ value, max }: CharacterCountProps) {
  const length = value.trim().length;
  const left = max - length;
  const step = countStep(left);
  const [announced, setAnnounced] = useState<{ step: number | undefined; words: string }>({ step: undefined, words: "" });
  if (announced.step !== step) {
    setAnnounced({ step, words: step === undefined ? "" : countAnnouncement(left) });
  }
  return (
    <>
      {step !== undefined && (
        <p className={left < 0 ? styles.countOver : styles.count}>{`${length.toLocaleString("en-US")} of ${max.toLocaleString("en-US")} characters`}</p>
      )}
      <span aria-live="polite" className={shared.visuallyHidden}>
        {announced.words}
      </span>
    </>
  );
}
