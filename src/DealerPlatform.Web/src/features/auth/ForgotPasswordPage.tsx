import { zodResolver } from "@hookform/resolvers/zod";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { Link } from "react-router";
import { z } from "zod";
import { api } from "../../api/client";
import { Banner, Button, Field, TextInput } from "../../ui";
import { AuthLayout } from "./AuthLayout";
import styles from "./AuthLayout.module.css";
import { send } from "./request";
import { paths } from "../../app/paths";

const schema = z.object({
  email: z
    .string()
    .trim()
    .min(1, "Enter your email address.")
    .regex(/^[^\s@]+@[^\s@]+$/, "Enter an email address like name@example.com."),
});
type ForgotValues = z.infer<typeof schema>;

/**
 * `/account/forgot-password`: asks for a reset link. The API answers the same whether or not the address has an account, and so
 * does this page.
 */
export function ForgotPasswordPage() {
  const [sent, setSent] = useState(false);
  const [problem, setProblem] = useState<{ id: number; title: string } | undefined>(undefined);
  const {
    register,
    handleSubmit,
    formState: { errors, isSubmitting },
  } = useForm<ForgotValues>({ resolver: zodResolver(schema), defaultValues: { email: "" } });

  const onSubmit = async ({ email }: ForgotValues) => {
    setProblem(undefined);
    const result = await send(api.POST("/api/account/password/forgot", { body: { email } }));
    if (result.ok) {
      setSent(true);
      return;
    }
    setProblem({ id: (problem?.id ?? 0) + 1, title: result.message });
  };

  if (sent) {
    return (
      <AuthLayout title="Check your email" step="sent">
        <p className={styles.text}>If an account uses that email address, we have sent it a link to choose a new password.</p>
        <p className={styles.text}>The email can take a few minutes to arrive. Check your junk or spam folder if you do not see it.</p>
        <p className={styles.text}>
          <Link to={paths.signIn}>Back to sign in</Link>
        </p>
      </AuthLayout>
    );
  }

  return (
    <AuthLayout title="Reset your password" step="form">
      {problem !== undefined && <Banner key={problem.id} tone="bad" title={problem.title} />}
      <p className={styles.text}>Enter the email address you sign in with. We will send you a link to choose a new password.</p>
      <form className={styles.form} noValidate onSubmit={(event) => void handleSubmit(onSubmit)(event)}>
        <Field label="Email address" required error={errors.email?.message}>
          <TextInput type="email" autoComplete="username" spellCheck={false} {...register("email")} />
        </Field>
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={isSubmitting}>
            Send reset link
          </Button>
        </div>
      </form>
      <p className={styles.text}>
        <Link to={paths.signIn}>Back to sign in</Link>
      </p>
    </AuthLayout>
  );
}
