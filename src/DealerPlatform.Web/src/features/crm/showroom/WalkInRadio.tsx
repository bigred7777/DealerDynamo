import styles from "./ShowroomPage.module.css";

export interface WalkInRadioProps {
  /** The group's name, shared by its radios. */
  name: string;
  label: string;
  checked: boolean;
  onChoose: () => void;
  /** Cannot be chosen now: it stays focusable and says so (never the native `disabled`, which drops focus). */
  unavailable?: boolean | undefined;
  describedBy?: string | undefined;
}

/** A native radio with its label. The arrow keys move between the radios of a group. */
export function WalkInRadio({ name, label, checked, onChoose, unavailable = false, describedBy }: WalkInRadioProps) {
  return (
    <label className={styles.radio}>
      <input
        type="radio"
        name={name}
        checked={checked}
        aria-disabled={unavailable ? true : undefined}
        aria-describedby={describedBy}
        onChange={() => {
          if (!unavailable) onChoose();
        }}
      />
      <span className={styles.wrap}>{label}</span>
    </label>
  );
}
