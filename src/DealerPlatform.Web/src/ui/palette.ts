/**
 * The single source of the colour tokens. `tokens.css` declares every `--color-*` variable with exactly these values; a test under
 * `config/` reads `tokens.css` from disk and fails when the two disagree, and the contrast table below is checked by the UI tests.
 * Plain data only: this module is also compiled with the Node tooling config.
 */
export const palette = {
  // Surfaces
  "--color-page": "#f4f6f8",
  "--color-surface": "#ffffff",
  "--color-surface-sunken": "#f4f6f8",
  // Text
  "--color-text": "#16202b",
  "--color-text-muted": "#4a5866",
  "--color-text-inverse": "#ffffff",
  // Links and the primary action
  "--color-link": "#1257a6",
  "--color-link-hover": "#0b3f7a",
  "--color-primary": "#1257a6",
  "--color-primary-hover": "#0b3f7a",
  "--color-danger": "#b42318",
  "--color-danger-hover": "#8f1c13",
  // Disabled controls (exempt from contrast rules, kept readable anyway)
  "--color-disabled-bg": "#c9d2da",
  "--color-disabled-text": "#3d4a57",
  // Lines: decorative dividers, and control boundaries that must meet 3:1
  "--color-border": "#d9dfe5",
  "--color-divider": "#e8ecf0",
  "--color-border-control": "#6b7885",
  "--color-focus": "#1257a6",
  // Progress bar
  "--color-track": "#e8ecf0",
  "--color-progress-info": "#1257a6",
  "--color-progress-warn": "#b45309",
  "--color-progress-bad": "#b42318",
  // Pill tones (text on background)
  "--color-pill-neutral-text": "#3d4a57",
  "--color-pill-neutral-bg": "#e6eaee",
  "--color-pill-good-text": "#14532d",
  "--color-pill-good-bg": "#dcefe2",
  "--color-pill-warn-text": "#7a4a00",
  "--color-pill-warn-bg": "#fbecd0",
  "--color-pill-bad-text": "#8a1c1c",
  "--color-pill-bad-bg": "#f8dada",
  "--color-pill-info-text": "#0f4a8a",
  "--color-pill-info-bg": "#dbe8f7",
  // Banner tones (title in the tone colour, body in the text colour, on a tinted background with a tinted border)
  "--color-banner-neutral-title": "#3d4a57",
  "--color-banner-neutral-bg": "#f4f6f8",
  "--color-banner-neutral-border": "#d9dfe5",
  "--color-banner-good-title": "#14532d",
  "--color-banner-good-bg": "#eef8f1",
  "--color-banner-good-border": "#b5dcc1",
  "--color-banner-warn-title": "#7a4a00",
  "--color-banner-warn-bg": "#fff8e8",
  "--color-banner-warn-border": "#ecd9a6",
  "--color-banner-bad-title": "#8a1c1c",
  "--color-banner-bad-bg": "#fdf0f0",
  "--color-banner-bad-border": "#e8b4b4",
  "--color-banner-info-title": "#0f4a8a",
  "--color-banner-info-bg": "#eef4fb",
  "--color-banner-info-border": "#b6cde9",
} as const;

export type ColorToken = keyof typeof palette;

/** The tones shared by `Pill`, `Banner` and toasts. */
export type Tone = "neutral" | "good" | "warn" | "bad" | "info";

export const tones: readonly Tone[] = ["neutral", "good", "warn", "bad", "info"];

export interface ContrastPair {
  /** What the pair is used for, as it appears in test names. */
  name: string;
  foreground: ColorToken;
  background: ColorToken;
  /** WCAG 2.1 AA: 4.5 for text, 3 for large text and for control boundaries and graphics (1.4.11). */
  minimum: 4.5 | 3;
}

export const pillPairs: readonly ContrastPair[] = tones.map((tone) => ({
  name: `pill ${tone}`,
  foreground: `--color-pill-${tone}-text`,
  background: `--color-pill-${tone}-bg`,
  minimum: 4.5,
}));

export const bannerPairs: readonly ContrastPair[] = tones.flatMap((tone): ContrastPair[] => [
  { name: `banner ${tone} title`, foreground: `--color-banner-${tone}-title`, background: `--color-banner-${tone}-bg`, minimum: 4.5 },
  { name: `banner ${tone} body`, foreground: "--color-text", background: `--color-banner-${tone}-bg`, minimum: 4.5 },
  { name: `banner ${tone} muted`, foreground: "--color-text-muted", background: `--color-banner-${tone}-bg`, minimum: 4.5 },
]);

export const basePairs: readonly ContrastPair[] = [
  { name: "body text on page", foreground: "--color-text", background: "--color-page", minimum: 4.5 },
  { name: "body text on surface", foreground: "--color-text", background: "--color-surface", minimum: 4.5 },
  { name: "muted text on page", foreground: "--color-text-muted", background: "--color-page", minimum: 4.5 },
  { name: "muted text on surface", foreground: "--color-text-muted", background: "--color-surface", minimum: 4.5 },
  { name: "muted text on sunken surface", foreground: "--color-text-muted", background: "--color-surface-sunken", minimum: 4.5 },
  { name: "link on page", foreground: "--color-link", background: "--color-page", minimum: 4.5 },
  { name: "link on surface", foreground: "--color-link", background: "--color-surface", minimum: 4.5 },
  { name: "link hover on surface", foreground: "--color-link-hover", background: "--color-surface", minimum: 4.5 },
  { name: "primary button text", foreground: "--color-text-inverse", background: "--color-primary", minimum: 4.5 },
  { name: "primary button text on hover", foreground: "--color-text-inverse", background: "--color-primary-hover", minimum: 4.5 },
  { name: "danger button text", foreground: "--color-text-inverse", background: "--color-danger", minimum: 4.5 },
  { name: "danger button text on hover", foreground: "--color-text-inverse", background: "--color-danger-hover", minimum: 4.5 },
  { name: "field error text on surface", foreground: "--color-pill-bad-text", background: "--color-surface", minimum: 4.5 },
  { name: "field error text on page", foreground: "--color-pill-bad-text", background: "--color-page", minimum: 4.5 },
  { name: "secondary button text", foreground: "--color-text", background: "--color-surface", minimum: 4.5 },
  { name: "selected tab text", foreground: "--color-text-inverse", background: "--color-text", minimum: 4.5 },
  { name: "disabled button text", foreground: "--color-disabled-text", background: "--color-disabled-bg", minimum: 4.5 },
  { name: "control boundary on surface", foreground: "--color-border-control", background: "--color-surface", minimum: 3 },
  { name: "control boundary on page", foreground: "--color-border-control", background: "--color-page", minimum: 3 },
  { name: "focus ring on surface", foreground: "--color-focus", background: "--color-surface", minimum: 3 },
  { name: "focus ring on page", foreground: "--color-focus", background: "--color-page", minimum: 3 },
  { name: "progress info on track", foreground: "--color-progress-info", background: "--color-track", minimum: 3 },
  { name: "progress warn on track", foreground: "--color-progress-warn", background: "--color-track", minimum: 3 },
  { name: "progress bad on track", foreground: "--color-progress-bad", background: "--color-track", minimum: 3 },
  { name: "progress track boundary on surface", foreground: "--color-border-control", background: "--color-surface", minimum: 3 },
];

export const contrastPairs: readonly ContrastPair[] = [...basePairs, ...pillPairs, ...bannerPairs];
