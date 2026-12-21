import { useContext } from "react";
import { CrmAreaContext, type CrmAreaValue } from "./crmAreaContext";

/** The CRM area's person, store, permissions and clock. Needs a `CrmAreaProvider` above it (the route table puts one over the area). */
export function useCrmArea(): CrmAreaValue {
  const value = useContext(CrmAreaContext);
  if (value === undefined) {
    throw new Error("useCrmArea() needs a CrmAreaProvider above it.");
  }
  return value;
}
