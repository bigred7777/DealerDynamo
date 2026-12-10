import { useId, type Key, type ReactNode } from "react";
import { cx } from "../cx";
import shared from "../shared.module.css";
import styles from "./Table.module.css";

export interface Column<T> {
  /** Unique within the table; used as the React key. */
  key: string;
  /** The column header text. Always required, even when hidden, so every column has a name. */
  header: string;
  cell: (row: T) => ReactNode;
  /** "end" for numbers. Default "start". */
  align?: "start" | "end";
  /** Render this column's cells as row headers (<th scope="row">), usually the name column. */
  rowHeader?: boolean;
  /** Keep the header for screen readers but hide it on screen, for example an actions column. */
  hideHeader?: boolean;
}

export interface TableProps<T> {
  columns: Column<T>[];
  rows: T[];
  rowKey: (row: T) => Key;
  /** Names the table and its scroll region. Visually hidden: the page heading normally shows the same thing. */
  caption: string;
  /** Shown in place of the body rows, under the headers, when there are no rows. */
  empty: ReactNode;
}

/** "end" as a data attribute for the CSS; nothing for the default. */
function alignOf<T>(column: Column<T>): "end" | undefined {
  return column.align === "end" ? "end" : undefined;
}

/**
 * A real <table> with a visually hidden caption and scope=col headers. No sorting or paging. A table wider than the screen scrolls
 * inside its own region, which is named by the caption and focusable so keyboard users can scroll it.
 */
export function Table<T>({ columns, rows, rowKey, caption, empty }: TableProps<T>) {
  const captionId = useId();
  return (
    // A scrollable region must be reachable by keyboard (WCAG 2.1.1); role=region with a name makes the stop meaningful.
    // eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex
    <div className={styles.scroller} role="region" aria-labelledby={captionId} tabIndex={0}>
      <table className={styles.table}>
        <caption id={captionId} className={shared.visuallyHidden}>
          {caption}
        </caption>
        <thead>
          <tr>
            {columns.map((column) => (
              <th key={column.key} scope="col" className={styles.header} data-align={alignOf(column)}>
                {column.hideHeader === true ? <span className={shared.visuallyHidden}>{column.header}</span> : column.header}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {rows.length === 0 ? (
            <tr>
              <td colSpan={columns.length} className={styles.empty}>
                {empty}
              </td>
            </tr>
          ) : (
            rows.map((row) => (
              <tr key={rowKey(row)}>
                {columns.map((column) => {
                  return column.rowHeader === true ? (
                    <th key={column.key} scope="row" className={cx(styles.cell, styles.rowHeader)} data-align={alignOf(column)}>
                      {column.cell(row)}
                    </th>
                  ) : (
                    <td key={column.key} className={styles.cell} data-align={alignOf(column)}>
                      {column.cell(row)}
                    </td>
                  );
                })}
              </tr>
            ))
          )}
        </tbody>
      </table>
    </div>
  );
}
