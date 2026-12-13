import type { Person } from "./peopleModel";
import { roleWords } from "./peopleWords";
import { listWords, rolesAt, type PeopleOptions } from "./roles";
import styles from "./PersonPage.module.css";

/** One store's roles in words: "Salesperson and Sales Manager", "No roles", or with roles the options do not list, "... and 1 other role". */
function rolesText(person: Pick<Person, "stores">, storeId: string, options: PeopleOptions): string {
  const { names, unknown } = rolesAt(person, storeId, options);
  if (names.length === 0 && unknown === 0) return roleWords.none;
  if (unknown === 0) return listWords(names);
  return names.length === 0 ? roleWords.others(unknown).replace(/^and /, "") : `${listWords(names)} ${roleWords.others(unknown)}`;
}

/** A person's roles, read only: with one store a line of role names, with more a line per store, named. */
export function RoleSummary({ person, options }: { person: Pick<Person, "stores">; options: PeopleOptions }) {
  if (options.stores.length === 1) return <>{rolesText(person, options.stores[0]?.id ?? "", options)}</>;
  return (
    <ul className={styles.storeRoles}>
      {options.stores.map((store) => (
        <li key={store.id}>
          <span className={styles.storeName}>{store.name}:</span> {rolesText(person, store.id, options)}
        </li>
      ))}
    </ul>
  );
}
