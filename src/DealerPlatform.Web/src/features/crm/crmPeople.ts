import { useQuery } from "@tanstack/react-query";
import { readApi } from "../../api/client";
import { toApiError } from "../../api/problem";
import type { PickerPerson } from "../../ui";
import { crmKeys } from "./crmKeys";
import type { AssignablePerson } from "./crmTypes";

/** The people the server lists (`{ userId, displayName }`) as `PersonPicker` takes them (`{ id, name }`), in the server's order. */
export function pickerPeople(people: readonly AssignablePerson[]): PickerPerson[] {
  return people.map((person) => ({ id: person.userId, name: person.displayName }));
}

/**
 * The people who can be given work at `storeId` (`listAssignablePeople`: active, `lead.write` there, by name), read only when `enabled`
 * (the person needs `lead.read` at the store, or the server answers 404). Names only, never addresses.
 */
export function useAssignablePeople(storeId: string, enabled = true) {
  return useQuery({
    queryKey: crmKeys.people(storeId),
    enabled,
    staleTime: 60_000,
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/api/crm/assignable-people", { params: { query: { rooftopId: storeId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
  });
}
