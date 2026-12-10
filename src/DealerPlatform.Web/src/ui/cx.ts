/** Joins class names, skipping empty ones (CSS module lookups are typed as possibly undefined). */
export function cx(...classes: (string | false | null | undefined)[]): string {
  return classes.filter(Boolean).join(" ");
}
