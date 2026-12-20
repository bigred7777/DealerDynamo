import { useId } from "react";
import { Select } from "../../../ui";
import { crmWords } from "../crmWords";
import { useCrmArea } from "./useCrmArea";
import styles from "./CrmShell.module.css";

/**
 * The store selector (design 5.1): a native select labelled "Store", shown only to a person with more than one CRM store. Choosing a
 * store changes what My day, Leads, Appointments and the Dashboard show; nothing about it goes in the address.
 */
export function StoreSelector() {
  const { store, stores, setStore } = useCrmArea();
  const id = useId();
  if (stores.length < 2) return null;
  return (
    <>
      <label htmlFor={id} className={styles.storeLabel}>
        {crmWords.store.label}
      </label>
      <Select
        id={id}
        value={store.rooftopId}
        onChange={(event) => {
          setStore(event.target.value);
        }}
      >
        {stores.map((option) => (
          <option key={option.rooftopId} value={option.rooftopId}>
            {option.name}
          </option>
        ))}
      </Select>
    </>
  );
}
