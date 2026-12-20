import { Button, Dialog } from "../../../ui";
import { CustomerSearchField } from "./CustomerSearchField";
import { customerWords } from "./customerWords";

export interface ChooseCustomerDialogProps {
  /** What the customer is chosen for, such as "Add a task: choose the customer". */
  title: string;
  onPick: (customer: { id: string; name: string }) => void;
  onClose: () => void;
}

/**
 * The first step of adding a task or booking an appointment from a list page (Task 15): find the customer with the server's search,
 * then the caller opens its own dialog for them. Cancel closes it; focus goes back to the button that opened it.
 */
export function ChooseCustomerDialog({ title, onPick, onClose }: ChooseCustomerDialogProps) {
  return (
    <Dialog
      title={title}
      onClose={onClose}
      footer={
        <Button variant="secondary" onClick={onClose}>
          {customerWords.pick.cancel}
        </Button>
      }
    >
      <CustomerSearchField onPick={onPick} />
    </Dialog>
  );
}
