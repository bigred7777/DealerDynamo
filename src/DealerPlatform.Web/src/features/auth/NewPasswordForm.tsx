import { zodResolver } from "@hookform/resolvers/zod";
import { useForm } from "react-hook-form";
import { z } from "zod";
import { Banner, Button, Field, TextInput } from "../../ui";
import styles from "./AuthLayout.module.css";

const schema = z
  .object({
    password: z.string().min(1, "Enter a new password."),
    confirm: z.string().min(1, "Type the new password again."),
  })
  .refine((values) => values.password === values.confirm, { error: "The two passwords are not the same.", path: ["confirm"] });
type NewPasswordValues = z.infer<typeof schema>;

/** A refusal to show above the form; `messages` are the password rules the API says were not met. */
export interface NewPasswordProblem {
  id: number;
  title: string;
  messages?: string[] | undefined;
}

export interface NewPasswordFormProps {
  submitLabel: string;
  /** Sends the new password. The fields are emptied afterwards, whatever the answer. */
  onSubmit: (password: string) => Promise<void>;
  problem?: NewPasswordProblem | undefined;
}

/** New password twice, for reset and for accepting an invite. The API checks the rules and lists any that were not met. */
export function NewPasswordForm({ submitLabel, onSubmit, problem }: NewPasswordFormProps) {
  const {
    register,
    handleSubmit,
    reset,
    formState: { errors, isSubmitting },
  } = useForm<NewPasswordValues>({ resolver: zodResolver(schema), defaultValues: { password: "", confirm: "" } });

  const submit = async ({ password }: NewPasswordValues) => {
    await onSubmit(password);
    reset({ password: "", confirm: "" });
  };

  return (
    <>
      {problem !== undefined && (
        <Banner key={problem.id} tone="bad" title={problem.title}>
          {problem.messages !== undefined && (
            <ul className={styles.messages}>
              {problem.messages.map((message) => (
                <li key={message}>{message}</li>
              ))}
            </ul>
          )}
        </Banner>
      )}
      <form className={styles.form} noValidate onSubmit={(event) => void handleSubmit(submit)(event)}>
        <Field
          label="New password"
          required
          help="At least 12 characters, with an upper-case letter, a lower-case letter, a number and a symbol."
          error={errors.password?.message}
        >
          <TextInput type="password" autoComplete="new-password" {...register("password")} />
        </Field>
        <Field label="Type the new password again" required error={errors.confirm?.message}>
          <TextInput type="password" autoComplete="new-password" {...register("confirm")} />
        </Field>
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={isSubmitting}>
            {submitLabel}
          </Button>
        </div>
      </form>
    </>
  );
}
