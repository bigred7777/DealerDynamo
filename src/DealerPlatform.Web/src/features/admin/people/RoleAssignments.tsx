import { useId, type Ref } from "react";
import { Checkbox } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { roleWords } from "./peopleWords";
import { toggleRole, type Assignments, type PeopleOptions, type RoleOption } from "./roles";
import styles from "./RoleAssignments.module.css";

export interface RoleAssignmentsProps {
  options: PeopleOptions;
  value: Assignments;
  onChange: (next: Assignments) => void;
  /** The Administrator box is ticked: the help says roles are optional then. */
  administrator: boolean;
  /** Shown under the roles and announced; the group is marked invalid. */
  error?: string | undefined;
  disabled?: boolean | undefined;
  /** The first box, to take focus when the roles are in error. */
  firstRef?: Ref<HTMLInputElement> | undefined;
}

/**
 * The roles a person has at each store (U2, U3): one checkbox per assignable role, named by the role with its one-line description. With
 * one store, a single list headed "Roles" (no store name); with more, a list per store under "Roles at each store", each named by its store.
 * Group Admin is never here: it is the Administrator box.
 */
export function RoleAssignments({ options, value, onChange, administrator, error, disabled, firstRef }: RoleAssignmentsProps) {
  const id = useId();
  const helpId = `${id}-help`;
  const errorId = `${id}-error`;
  const hasError = error !== undefined && error !== "";
  const describedBy = hasError ? `${helpId} ${errorId}` : helpId;
  const single = options.stores.length === 1;

  const boxes = (storeId: string, storeIndex: number) =>
    options.roles.map((role: RoleOption, roleIndex) => {
      const descriptionId = `${id}-${String(storeIndex)}-${String(roleIndex)}`;
      return (
        <div key={role.id} className={styles.role}>
          <Checkbox
            ref={storeIndex === 0 && roleIndex === 0 ? firstRef : undefined}
            label={role.name}
            checked={(value[storeId] ?? []).includes(role.id)}
            disabled={disabled}
            aria-describedby={descriptionId}
            onChange={(event) => {
              onChange(toggleRole(value, storeId, role.id, event.target.checked, options));
            }}
          />
          <p id={descriptionId} className={styles.description}>
            {role.description}
          </p>
        </div>
      );
    });

  return (
    <fieldset className={styles.group} aria-describedby={describedBy} aria-invalid={hasError ? true : undefined}>
      <legend className={styles.legend}>{single ? roleWords.legend : roleWords.legendEachStore}</legend>
      <p id={helpId} className={styles.help}>
        {administrator ? roleWords.helpAdministrator : roleWords.help}
      </p>
      {single ? (
        <div className={styles.roles}>{boxes(options.stores[0]?.id ?? "", 0)}</div>
      ) : (
        options.stores.map((store, index) => (
          <fieldset key={store.id} className={styles.store}>
            <legend className={styles.storeName}>{store.name}</legend>
            <div className={styles.roles}>{boxes(store.id, index)}</div>
          </fieldset>
        ))
      )}
      <div aria-live="polite">
        {hasError && (
          <p id={errorId} className={styles.error}>
            <span className={shared.visuallyHidden}>Error:</span> <span>{error}</span>
          </p>
        )}
      </div>
    </fieldset>
  );
}
