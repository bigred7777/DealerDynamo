/** The request to Twilio Support from the operations guide (`crm-intake.md`, "Twilio: disabling the default STOP handling"). */
export function supportRequest(subaccount: string | undefined): string {
  return (
    "Please disable default opt-out keyword handling (STOP/START/HELP auto-replies and blocking) for subaccount " +
    `${subaccount ?? "<the dealer's subaccount ID>"} under our ISV parent account <DealerDynamo's parent account ID>; our application ` +
    "processes opt-out keywords and sends the confirmations. Please confirm when done."
  );
}

