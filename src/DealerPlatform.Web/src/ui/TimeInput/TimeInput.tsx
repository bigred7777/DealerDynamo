import { DayOrTimeInput } from "../DateInput/DateInput";
import type { TextInputProps } from "../TextInput/TextInput";

export interface TimeInputProps extends Omit<TextInputProps, "type"> {
  /**
   * The chosen time in the house style, shown beside the control and read first in its description, for example "8:00 AM, Eastern
   * Time" (`formatTimeOfDay` and the store's zone name in the CRM area) when the store's zone is not the viewer's.
   */
  echo?: string | undefined;
}

/**
 * A native time input (`type="time"`). Its value is a time of day, "HH:mm" (24-hour), or "" when empty or not yet a whole time. `step`
 * defaults to 300 (five minutes): it sets how the browser's spinner moves and hides seconds, but a time typed off the step is still a
 * value (forms are `noValidate`), so the form's own validation decides whether it is allowed. It knows neither the day nor the zone.
 * Inside a Field it is labelled and described by it; spreads React Hook Form's register().
 */
export function TimeInput({ step = 300, ...rest }: TimeInputProps) {
  return <DayOrTimeInput {...rest} step={step} type="time" />;
}
