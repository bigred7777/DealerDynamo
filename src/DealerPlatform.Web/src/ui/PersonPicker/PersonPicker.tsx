import { Select, type SelectProps } from "../Select/Select";

/** One person to choose: an id and a name to show (no address, ever). */
export interface PickerPerson {
  id: string;
  name: string;
}

export interface PersonPickerProps extends Omit<SelectProps, "children" | "multiple"> {
  /** One store's people, in the order to show them (the server's order, by name). Ids as the API gives them. */
  people: readonly PickerPerson[];
  /** The signed-in person: "(you)" after their name. */
  youId?: string | undefined;
  /** A first choice whose value is "": "Nobody" where nobody is a valid answer, "Choose a person" where someone must be chosen. */
  noneLabel?: string | undefined;
  /**
   * The person the record has now. When they are not in `people` (they left, or may no longer be chosen) they are kept as a last
   * choice, "{name} (no longer available)", so the select shows them and a save leaves them in place rather than choosing someone else.
   */
  current?: PickerPerson | undefined;
}

const same = (a: string, b: string | undefined) => b !== undefined && a.toLowerCase() === b.toLowerCase();

/**
 * A native select of people (a Select: inside a Field it is labelled and described by it; spreads React Hook Form's register()). The
 * browser gives the keyboard, typing a name's first letters to jump to it, and the platform's own list on phones. It does not fetch,
 * sort or filter: the caller passes one store's people. "Name unavailable" is shown as the server sends it. With nobody to choose and
 * no none choice, it says "No one available" and is disabled.
 */
export function PersonPicker({ people, youId, noneLabel, current, disabled, ...rest }: PersonPickerProps) {
  const missing = current !== undefined && !people.some((person) => same(person.id, current.id)) ? current : undefined;
  const nobody = people.length === 0 && noneLabel === undefined && missing === undefined;
  return (
    <Select {...rest} disabled={nobody ? true : disabled}>
      {nobody && <option value="">No one available</option>}
      {noneLabel !== undefined && <option value="">{noneLabel}</option>}
      {people.map((person) => (
        <option key={person.id} value={person.id}>
          {same(person.id, youId) ? `${person.name} (you)` : person.name}
        </option>
      ))}
      {missing !== undefined && <option value={missing.id}>{`${missing.name} (no longer available)`}</option>}
    </Select>
  );
}
