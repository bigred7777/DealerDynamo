import { createContext, useContext } from "react";

/** What a Field tells the control inside it. TextInput, TextArea, Select and Checkbox read it; other elements are not wired. */
export interface FieldControlContext {
  id: string;
  /** Help id, then error id (error last), or undefined when there is neither. */
  describedBy: string | undefined;
  invalid: boolean;
  required: boolean;
}

export const FieldContext = createContext<FieldControlContext | null>(null);

/** Props to spread on a control: the Field's wiring merged with the control's own id and aria-describedby, which win and come first. */
export function useFieldControlProps(own: { id?: string | undefined; "aria-describedby"?: string | undefined }) {
  const field = useContext(FieldContext);
  if (field === null) {
    return { id: own.id, "aria-describedby": own["aria-describedby"] };
  }
  const describedBy = [own["aria-describedby"], field.describedBy].filter(Boolean).join(" ");
  return {
    id: own.id ?? field.id,
    "aria-describedby": describedBy === "" ? undefined : describedBy,
    "aria-invalid": field.invalid ? (true as const) : undefined,
    // aria-required only: a native required attribute would let the browser's validation bubble pre-empt React Hook Form and
    // the Field's own error.
    "aria-required": field.required ? (true as const) : undefined,
  };
}
