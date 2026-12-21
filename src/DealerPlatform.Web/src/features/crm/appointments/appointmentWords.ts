/**
 * The Appointments page's words (design 5.2 screen 9), in the dealer's voice: "store", never "rooftop"; no em dashes; dates and times
 * come from `crmTime.ts`. No sentence holds an appointment's notes or a customer's name, number or address: rows put the name in on
 * their own, and the count line and toasts never carry them.
 */
const appointments = (n: number) => (n === 1 ? "1 appointment" : `${String(n)} appointments`);

export const appointmentWords = {
  title: "Appointments",
  readOnly: "You can see the appointments but not change them.",
  // The day.
  day: "Day",
  dayGroup: "Choose the day",
  previousDay: "Previous day",
  nextDay: "Next day",
  today: "Today",
  // Whose.
  whose: "Whose appointments",
  everyone: "Everyone",
  mine: "Mine",
  // The list.
  loading: "Loading the appointments",
  failed: "The appointments could not be loaded",
  gone: (store: string) => `You no longer have access to the appointments at ${store}.`,
  count: appointments,
  order: "In order of start time.",
  cancelledListed: "Cancelled appointments are listed too.",
  listOn: (day: string) => `Appointments on ${day}`,
  pages: "Appointment pages",
  none: (day: string) => `No appointments on ${day}.`,
  noneMine: (day: string) => `You have no appointments on ${day}.`,
  // Book.
  book: "Book appointment",
  pickTitle: "Book an appointment: choose the customer",
} as const;
