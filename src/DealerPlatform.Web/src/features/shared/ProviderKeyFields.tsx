import type { ReactNode } from "react";
import type { FieldErrors, UseFormRegister } from "react-hook-form";
import { Field, TextInput } from "../../ui";
import type { KeyProvider, ProviderKeyValues } from "./providerKeys";

interface FieldWords {
  label: string;
  help: string;
}

/** The words of the key fields: each console speaks to its own reader. */
export interface ProviderKeyFieldWords {
  authToken: FieldWords;
  /** Between the Auth Token and the API key fields. */
  apiKeyAdvice: ReactNode;
  apiKeySid: FieldWords;
  apiKeySecret: FieldWords;
  apiKey: FieldWords;
}

export interface ProviderKeyFieldsProps {
  provider: KeyProvider;
  register: UseFormRegister<ProviderKeyValues>;
  errors: FieldErrors<ProviderKeyValues>;
  words: ProviderKeyFieldWords;
  /** The class of the advice paragraph. */
  adviceClassName?: string | undefined;
}

/**
 * The key fields of a provider (Twilio: Auth Token, then the optional API key SID and secret; SendGrid: the API key), shared by the
 * staff console's and the dealer's keys forms. Secret fields are `type="password"` with `autocomplete="new-password"`; the API key SID
 * (not a secret) is plain text with `autocomplete="off"`. Only the `Field`s and the advice: each form keeps its own layout.
 */
export function ProviderKeyFields({ provider, register, errors, words, adviceClassName }: ProviderKeyFieldsProps) {
  const secretField = (name: "authToken" | "apiKeySecret" | "apiKey", required: boolean) => (
    <Field label={words[name].label} help={words[name].help} required={required} error={errors[name]?.message}>
      {/* Browsers ignore "off" on password fields and may offer to save the key: "new-password" stops that and any autofill. */}
      <TextInput type="password" autoComplete="new-password" spellCheck={false} {...register(name)} />
    </Field>
  );
  if (provider === "SendGrid") return secretField("apiKey", true);
  return (
    <>
      {secretField("authToken", true)}
      <p className={adviceClassName}>{words.apiKeyAdvice}</p>
      <Field label={words.apiKeySid.label} help={words.apiKeySid.help} error={errors.apiKeySid?.message}>
        <TextInput autoComplete="off" spellCheck={false} {...register("apiKeySid")} />
      </Field>
      {secretField("apiKeySecret", false)}
    </>
  );
}
