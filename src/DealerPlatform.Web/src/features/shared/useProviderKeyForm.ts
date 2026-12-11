import { zodResolver } from "@hookform/resolvers/zod";
import { useRef } from "react";
import { useForm, type FieldErrors, type Path, type Resolver, type UseFormReturn } from "react-hook-form";
import {
  credentialsOf,
  emptyKeyValues,
  secretKeyFields,
  sendGridKeysSchema,
  twilioKeysSchema,
  type KeyProvider,
  type ProviderCredentialsBody,
  type ProviderKeyValues,
} from "./providerKeys";

export interface ProviderKeyForm {
  form: UseFormReturn<ProviderKeyValues>;
  /** Puts the keys aside for the one request about to start. Call just before `mutateAsync`. */
  prepare: (values: ProviderKeyValues) => void;
  /**
   * Takes the keys out for the request: call it first thing in the mutation function, before any await. The keys are no longer held
   * here afterwards; nothing else ever holds them but the request's body. Throws when there are none (a run not started by `prepare`).
   */
  take: () => ProviderCredentialsBody;
  /**
   * After every submit, accepted, refused or without an answer: the keys leave the hand-over, the mutation lets go of its run, and the
   * secret fields are emptied. The API key SID (not a secret) is kept after a refusal, for the retry.
   */
  clearAfterSubmit: (accepted: boolean, resetMutation: () => void) => void;
  /** A submit refused by the form's own rules: the secret fields are emptied too, and the first problem gets focus. */
  onInvalid: (invalid: FieldErrors<ProviderKeyValues>) => void;
  /** Empties the secret fields (a deliberate action, such as Reload). */
  clearSecrets: () => void;
}

/**
 * The key fields' form and the hand-over of the keys to exactly one request, shared by the staff console's and the dealer's keys
 * forms. The keys are never a mutation's variables: they sit in a ref between `prepare` and `take`, and are gone from it once the
 * request starts. The caller keeps its own mutation (the staff console's or the dealer area's, both with `gcTime: 0`).
 */
export function useProviderKeyForm(provider: KeyProvider): ProviderKeyForm {
  const outgoing = useRef<ProviderCredentialsBody | undefined>(undefined);
  const twilio = provider === "Twilio";
  const form = useForm<ProviderKeyValues>({
    resolver: (twilio ? zodResolver(twilioKeysSchema) : zodResolver(sendGridKeysSchema)) as unknown as Resolver<ProviderKeyValues>,
    defaultValues: { ...emptyKeyValues },
  });
  const { reset, getValues, setValue, setFocus } = form;
  const clearSecrets = () => {
    for (const name of secretKeyFields) setValue(name, "");
  };
  return {
    form,
    prepare: (values) => {
      outgoing.current = credentialsOf(provider, values);
    },
    take: () => {
      const credentials = outgoing.current;
      outgoing.current = undefined;
      if (credentials === undefined) throw new Error("There are no keys to send.");
      return credentials;
    },
    clearAfterSubmit: (accepted, resetMutation) => {
      outgoing.current = undefined;
      resetMutation();
      reset({ ...emptyKeyValues, apiKeySid: accepted ? "" : getValues("apiKeySid") });
    },
    onInvalid: (invalid) => {
      clearSecrets();
      const first = Object.keys(invalid)[0];
      if (first !== undefined) setFocus(first as Path<ProviderKeyValues>);
    },
    clearSecrets,
  };
}
