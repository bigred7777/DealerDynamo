import { useState } from "react";
import { useNavigate } from "react-router";
import { paths } from "../../app/paths";
import { useAuth } from "../../app/useAuth";
import { Button, type ButtonVariant } from "../../ui";
import shared from "../../ui/shared.module.css";
import { systemClock, type ViewAsClock } from "./clock";
import { rememberSession } from "./sessionStore";
import { StartViewAs, type ViewAsTenant } from "./StartViewAs";

export interface ViewAsButtonProps {
  tenant: ViewAsTenant;
  variant?: ButtonVariant;
  /** Tests: a clock they move by hand. */
  clock?: ViewAsClock | undefined;
}

/**
 * "View as dealer admin" (named "View as dealer admin, {dealer}"), for a dealer row and the dealer's page: opens `StartViewAs` in a
 * dialog; with a session (started or carried on) it is kept in memory and the dealer's area opens at `/view-as/{id}`. Nothing for a
 * Closed dealer (decision 5).
 */
export function ViewAsButton({ tenant, variant = "secondary", clock = systemClock }: ViewAsButtonProps) {
  const [open, setOpen] = useState(false);
  const navigate = useNavigate();
  const auth = useAuth();
  if (tenant.status === "Closed") return null;
  return (
    <>
      <Button
        variant={variant}
        onClick={() => {
          setOpen(true);
        }}
      >
        {/* The visible words lead the accessible name (WCAG 2.5.3): "View as dealer admin, {dealer}". */}
        View as dealer admin<span className={shared.visuallyHidden}>, {tenant.name}</span>
      </Button>
      {open && (
        <StartViewAs
          tenant={tenant}
          frame="dialog"
          clock={clock}
          onCancel={() => {
            setOpen(false);
          }}
          onReady={(session) => {
            const operatorId = auth.operator?.id;
            if (operatorId === undefined) return;
            rememberSession(session, operatorId);
            setOpen(false);
            void navigate(paths.viewAs(tenant.id).overview);
          }}
        />
      )}
    </>
  );
}
