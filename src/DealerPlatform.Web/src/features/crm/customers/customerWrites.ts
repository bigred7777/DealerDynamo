import { useQueryClient } from "@tanstack/react-query";
import type { ApiClient } from "../../../api/client";
import { ifMatch } from "../../../api/etag";
import { toApiError } from "../../../api/problem";
import { useAppMutation } from "../../../api/useAppMutation";
import { crmKeys } from "../crmKeys";
import type { CustomerCreateRequest } from "../crmTypes";
import type { CustomerProfilePatch } from "./customerProfilePatch";

/**
 * The customer writes (design 5.2 screens 6 and 7), each through `useAppMutation`. A refusal throws the `ApiError` for the screen to word.
 * Every write that succeeds re-reads the customer and the customer lists (a list row shows names, the primary email and phone and the
 * duplicate mark). Variables hold a customer's details, so a finished mutation is not kept (`gcTime: 0`).
 */
function useCustomerWrite<Variables, Result>(run: (variables: Variables, api: ApiClient) => Promise<Result>, customerOf: (variables: Variables, result: Result) => string) {
  const queryClient = useQueryClient();
  return useAppMutation({
    gcTime: 0,
    mutationFn: (variables: Variables, { api }) => run(variables, api),
    onSuccess: async (result, variables) => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: crmKeys.customer(customerOf(variables, result)) }),
        queryClient.invalidateQueries({ queryKey: crmKeys.customerLists() }),
      ]);
    },
  });
}

export function useCreateCustomer() {
  return useCustomerWrite(
    async (body: CustomerCreateRequest, api) => {
      const { data, error, response } = await api.POST("/api/customers", { body });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data.id;
    },
    (_body, id) => id,
  );
}

export interface UpdateCustomer {
  id: string;
  etag: string;
  patch: CustomerProfilePatch;
}

/** A merge patch of the profile with If-Match: only the keys the person changed. */
export function useUpdateCustomer() {
  return useCustomerWrite(
    async ({ id, etag, patch }: UpdateCustomer, api) => {
      const { error, response } = await api.PATCH("/api/customers/{id}", { params: { path: { id }, header: ifMatch(etag) }, body: patch });
      if (!response.ok) throw toApiError(response, error);
    },
    ({ id }) => id,
  );
}

export interface AddPoint {
  id: string;
  value: string;
  label: "Home" | "Work" | "Mobile" | "Other";
  isPrimary: boolean;
}

export function useAddEmail() {
  return useCustomerWrite(
    async ({ id, value, label, isPrimary }: AddPoint, api) => {
      const { error, response } = await api.POST("/api/customers/{id}/emails", { params: { path: { id } }, body: { address: value, label, isPrimary } });
      if (!response.ok) throw toApiError(response, error);
    },
    ({ id }) => id,
  );
}

export function useAddPhone() {
  return useCustomerWrite(
    async ({ id, value, label, isPrimary }: AddPoint, api) => {
      const { error, response } = await api.POST("/api/customers/{id}/phones", { params: { path: { id } }, body: { number: value, label, isPrimary } });
      if (!response.ok) throw toApiError(response, error);
    },
    ({ id }) => id,
  );
}

export interface PointOf {
  id: string;
  pointId: string;
  kind: "email" | "phone";
}

export function useRemovePoint() {
  return useCustomerWrite(
    async ({ id, pointId, kind }: PointOf, api) => {
      const { error, response } =
        kind === "email"
          ? await api.DELETE("/api/customers/{id}/emails/{pointId}", { params: { path: { id, pointId } } })
          : await api.DELETE("/api/customers/{id}/phones/{pointId}", { params: { path: { id, pointId } } });
      if (!response.ok) throw toApiError(response, error);
    },
    ({ id }) => id,
  );
}

export function useClearBounce() {
  return useCustomerWrite(
    async ({ id, pointId }: Omit<PointOf, "kind">, api) => {
      const { error, response } = await api.DELETE("/api/customers/{id}/emails/{pointId}/undeliverable", { params: { path: { id, pointId } } });
      if (!response.ok) throw toApiError(response, error);
    },
    ({ id }) => id,
  );
}

export interface ConsentWrite {
  id: string;
  channel: "Sms" | "Email";
  /** The point as the customer page lists it (normalised by the server). */
  contactPoint: string;
  /** OptIn: the customer told staff they agree. OptOut: they asked to stop (the server's staff opt-out). */
  status: "OptIn" | "OptOut";
}

/** Staff-recorded consent. The server records it as Verbal, by the signed-in person; no evidence note is sent (ruling Q9). */
export function useRecordConsent() {
  return useCustomerWrite(
    async ({ id, channel, contactPoint, status }: ConsentWrite, api) => {
      const { error, response } = await api.POST("/api/customers/{id}/consents", { params: { path: { id } }, body: { channel, contactPoint, status } });
      if (!response.ok) throw toApiError(response, error);
    },
    ({ id }) => id,
  );
}
