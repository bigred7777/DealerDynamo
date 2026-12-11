import styles from "./AdminPagePlaceholder.module.css";

/**
 * Stands in for an area page a later task builds (onboarding, providers, settings, limits, usage, history). The shell gives it its
 * heading and title; it requests nothing.
 */
export function AdminPagePlaceholder() {
  return <p className={styles.text}>This page is on its way. You will find it here soon.</p>;
}
