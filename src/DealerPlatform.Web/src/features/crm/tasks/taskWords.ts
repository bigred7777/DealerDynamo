/**
 * The Tasks page's words (design 5.2 screen 8) and the Reassign dialog's, in the dealer's voice: "store", never "rooftop"; no em dashes;
 * dates and times come from `crmTime.ts`. No sentence holds a task's title, an outcome or a customer's name, number or address: rows put
 * the title and the customer's name in on their own, and toasts and announcements never carry them.
 */

/** "Harbor Motors", "Harbor Motors and Bay Motors", "Bay Motors, Harbor Motors and Pier Motors". */
export function storeList(names: readonly string[]): string {
  if (names.length <= 1) return names[0] ?? "";
  return `${names.slice(0, -1).join(", ")} and ${names[names.length - 1] ?? ""}`;
}

const tasks = (n: number) => (n === 1 ? "1 task" : `${String(n)} tasks`);

export const taskWords = {
  title: "Tasks",
  // Whose tasks are listed: true for each kind of person (the server's TaskService.Visible).
  onlyYours: "Only your tasks are listed.",
  yours: "Your tasks.",
  theirs: (person: string, stores: string) => `${person}'s tasks at ${stores}, and their tasks linked only to a customer.`,
  readOnly: "You can see your tasks but not change them.",
  // Filters.
  filters: "Filter tasks",
  whose: "Whose tasks",
  mine: "My tasks",
  status: "Status",
  statuses: { Open: "Open", Completed: "Completed", Cancelled: "Cancelled" },
  due: "Due",
  dueChoices: { "": "Any time", todayOrOverdue: "Today or overdue", overdue: "Overdue" },
  show: "Show tasks",
  clear: "Clear filters",
  peopleFailed: "The people could not be loaded.",
  // The list.
  loading: "Loading the tasks",
  failed: "The tasks could not be loaded",
  count: tasks,
  noMatch: "No tasks match these filters.",
  order: "Soonest due first.",
  pages: "Task pages",
  emptyOpen: "You have no open tasks.",
  emptyCompleted: "You have no completed tasks.",
  emptyCancelled: "You have no cancelled tasks.",
  theirEmpty: (person: string) => `${person} has no tasks here that you can see.`,
  groups: { overdue: "Overdue", today: "Today", later: "Later", none: "No due date" },
  list: (group: string) => `Tasks: ${group}`,
  doneList: "Tasks",
  // A row.
  overdue: (when: string) => `Overdue: due ${when}`,
  dueToday: (time: string) => `Due today at ${time}`,
  dueOn: (when: string) => `Due ${when}`,
  noDue: "No due date",
  completedOn: (when: string) => `Completed ${when}`,
  cancelled: "Cancelled",
  highPriority: "High priority",
  customerNoName: "Customer with no name",
  nameUnavailable: "Name unavailable",
  complete: "Complete",
  cancelTask: "Cancel task",
  reassign: "Reassign",
  // Add a task.
  addTask: "Add task",
  pickTitle: "Add a task: choose the customer",
  // Reassign.
  reassignTitle: "Reassign task",
  reassignHelp: "Only the task moves. Its lead stays with whoever has it.",
  assignedToField: "Assigned to",
  save: "Reassign",
  close: "Close",
  cancel: "Cancel",
  loadingPeople: "Loading the people",
  samePerson: "They already have this task. Choose someone else.",
  choose: "Choose who gets this task.",
  reassigned: "Task reassigned.",
  notSaved: "The task was not reassigned.",
  stale: "Someone else changed this record after you opened it.",
  staleNext: "Reload to see it as it is now. Your choice stays.",
  reload: "Reload",
  changedPerson: (name: string) => `Someone else gave it to ${name}. Save gives it to the person you chose.`,
  nowDone: (status: "Completed" | "Cancelled") => `This task is now ${status === "Completed" ? "completed" : "cancelled"}. It can no longer be reassigned.`,
  gone: "This task is no longer available to you.",
  personGone: (name: string) => `${name} can no longer be given this task. Choose someone else.`,
  personGoneNoName: "That person can no longer be given this task. Choose someone else.",
  unclear: "We could not tell whether the task was reassigned.",
  unclearNext: "The tasks were read again. Check the task before you try again.",
  unclearNotRead: "We could not read the tasks again. Check your connection, then reload the page before you try again.",
} as const;
