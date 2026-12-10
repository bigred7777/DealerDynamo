import { encode } from "uqr";
import { useMemo } from "react";
import styles from "./QrCode.module.css";

export interface QrCodeProps {
  /** The text to encode (here the otpauth link). Drawn in the browser; nothing is fetched. */
  value: string;
  /** The SVG's accessible name. */
  label: string;
}

/** Light modules around the code, as the QR specification asks. */
const quietZone = 4;

/** One SVG path through every dark module: a 1x1 square per module, in module units. The size includes the quiet zone. */
function modulePath(value: string): { path: string; size: number } {
  const { data, size } = encode(value, { ecc: "M", border: quietZone });
  const parts: string[] = [];
  data.forEach((row, y) => {
    row.forEach((dark, x) => {
      if (dark) {
        parts.push(`M${String(x)} ${String(y)}h1v1h-1z`);
      }
    });
  });
  return { path: parts.join(""), size };
}

/**
 * A QR code drawn as SVG elements through React: no image request, no data URL, no inline style and no injected markup, so it
 * fits the app's Content-Security-Policy. Colours come from the stylesheet.
 */
export function QrCode({ value, label }: QrCodeProps) {
  const { path, size } = useMemo(() => modulePath(value), [value]);
  const box = `0 0 ${String(size)} ${String(size)}`;
  return (
    <svg className={styles.qr} viewBox={box} role="img" aria-label={label} shapeRendering="crispEdges" focusable="false">
      <rect className={styles.light} x="0" y="0" width={size} height={size} />
      <path className={styles.dark} d={path} />
    </svg>
  );
}
