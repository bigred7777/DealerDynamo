import type { UseFormRegisterReturn } from "react-hook-form";
import { Select, TextArea, TextInput } from "../../ui";
import type { SettingControl } from "../settings/settingCatalog";
import { timeZoneOptions } from "./timeZones";

export interface SettingValueFieldProps {
  control: SettingControl;
  /** `register("value")` of the panel's form. */
  field: UseFormRegisterReturn;
  /** The value the panel opened with (a time zone not in the list is offered as itself). */
  initial: string;
  /** The panel's own CSS module: its `number`, `time` and `text` classes set the width of each kind of input. */
  classNames: { readonly [name: string]: string | undefined };
}

/**
 * The input for a setting's new value, by control: a choice in words for yes/no, a choice, a time zone from the list, a whole number,
 * a time of day, or text (one line or several). Shared by the staff console's change panel and the dealer area's; it goes inside a
 * `Field`, which wires its label, help and error through context.
 */
export function SettingValueField({ control, field, initial, classNames }: SettingValueFieldProps) {
  switch (control.type) {
    case "yesNo":
      return (
        <Select {...field}>
          <option value="">Choose a value</option>
          <option value="true">{control.yes}</option>
          <option value="false">{control.no}</option>
        </Select>
      );
    case "choice":
      return (
        <Select {...field}>
          <option value="">Choose a value</option>
          {control.options.map((option) => (
            <option key={option.value} value={option.value}>
              {option.label}
            </option>
          ))}
        </Select>
      );
    case "timeZone": {
      const listed = timeZoneOptions.some((o) => o.windowsId === initial);
      return (
        <Select {...field}>
          <option value="">Choose a time zone</option>
          {!listed && initial !== "" && <option value={initial}>{initial}</option>}
          {timeZoneOptions.map((option) => (
            <option key={option.windowsId} value={option.windowsId}>
              {option.label}
            </option>
          ))}
        </Select>
      );
    }
    case "number":
      return <TextInput inputMode="numeric" autoComplete="off" className={classNames["number"]} {...field} />;
    case "time":
      return <TextInput type="time" className={classNames["time"]} {...field} />;
    case "text":
      return control.multiline ? <TextArea {...field} /> : <TextInput autoComplete="off" className={classNames["text"]} {...field} />;
    default:
      // A read-only setting never opens a change panel.
      return <TextInput readOnly {...field} />;
  }
}
