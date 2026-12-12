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
  // The side menu (dark, as in the mockups), with its own focus ring colour
  "--color-menu-bg": "#12202e",
  "--color-menu-text": "#c3d0db",
  "--color-menu-text-strong": "#e6edf3",
  "--color-menu-text-muted": "#9fb1c1",
  "--color-menu-hover-bg": "#1c3043",
  "--color-menu-current-bg": "#24384c",
  "--color-menu-current-text": "#ffffff",
  "--color-menu-current-marker": "#7db8f5",
  "--color-menu-focus": "#8cc8ff",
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
  /** "text" pairs must meet 4.5:1 (a test enforces it); only "boundary" (control edges, focus ring) and "graphic" pairs may use 3:1. */
  kind: "text" | "boundary" | "graphic";
  /** WCAG 2.1 AA: 4.5 for text, 3 for control boundaries and graphics (1.4.11). Large text is not used to relax any pair. */
  minimum: 4.5 | 3;
}

export const pillPairs: readonly ContrastPair[] = tones.map((tone) => ({
  name: `pill ${tone}`,
  foreground: `--color-pill-${tone}-text`,
  background: `--color-pill-${tone}-bg`,
  kind: "text",
  minimum: 4.5,
}));

export const bannerPairs: readonly ContrastPair[] = tones.flatMap((tone): ContrastPair[] => [
  { name: `banner ${tone} title`, foreground: `--color-banner-${tone}-title`, background: `--color-banner-${tone}-bg`, kind: "text", minimum: 4.5 },
  { name: `banner ${tone} body`, foreground: "--color-text", background: `--color-banner-${tone}-bg`, kind: "text", minimum: 4.5 },
  { name: `banner ${tone} muted`, foreground: "--color-text-muted", background: `--color-banner-${tone}-bg`, kind: "text", minimum: 4.5 },
]);

export const basePairs: readonly ContrastPair[] = [
  { name: "body text on page", foreground: "--color-text", background: "--color-page", kind: "text", minimum: 4.5 },
  { name: "body text on surface", foreground: "--color-text", background: "--color-surface", kind: "text", minimum: 4.5 },
  { name: "muted text on page", foreground: "--color-text-muted", background: "--color-page", kind: "text", minimum: 4.5 },
  { name: "muted text on surface", foreground: "--color-text-muted", background: "--color-surface", kind: "text", minimum: 4.5 },
  { name: "muted text on sunken surface", foreground: "--color-text-muted", background: "--color-surface-sunken", kind: "text", minimum: 4.5 },
  { name: "link on page", foreground: "--color-link", background: "--color-page", kind: "text", minimum: 4.5 },
  { name: "link on surface", foreground: "--color-link", background: "--color-surface", kind: "text", minimum: 4.5 },
  { name: "link hover on surface", foreground: "--color-link-hover", background: "--color-surface", kind: "text", minimum: 4.5 },
  { name: "primary button text", foreground: "--color-text-inverse", background: "--color-primary", kind: "text", minimum: 4.5 },
  { name: "primary button text on hover", foreground: "--color-text-inverse", background: "--color-primary-hover", kind: "text", minimum: 4.5 },
  { name: "danger button text", foreground: "--color-text-inverse", background: "--color-danger", kind: "text", minimum: 4.5 },
  { name: "danger button text on hover", foreground: "--color-text-inverse", background: "--color-danger-hover", kind: "text", minimum: 4.5 },
  { name: "field error text on surface", foreground: "--color-pill-bad-text", background: "--color-surface", kind: "text", minimum: 4.5 },
  { name: "field error text on page", foreground: "--color-pill-bad-text", background: "--color-page", kind: "text", minimum: 4.5 },
  { name: "secondary button text", foreground: "--color-text", background: "--color-surface", kind: "text", minimum: 4.5 },
  { name: "selected tab text", foreground: "--color-text-inverse", background: "--color-text", kind: "text", minimum: 4.5 },
  { name: "disabled button text", foreground: "--color-disabled-text", background: "--color-disabled-bg", kind: "text", minimum: 4.5 },
  { name: "control boundary on surface", foreground: "--color-border-control", background: "--color-surface", kind: "boundary", minimum: 3 },
  { name: "control boundary on page", foreground: "--color-border-control", background: "--color-page", kind: "boundary", minimum: 3 },
  { name: "focus ring on surface", foreground: "--color-focus", background: "--color-surface", kind: "boundary", minimum: 3 },
  { name: "focus ring on page", foreground: "--color-focus", background: "--color-page", kind: "boundary", minimum: 3 },
  { name: "progress info on track", foreground: "--color-progress-info", background: "--color-track", kind: "graphic", minimum: 3 },
  { name: "progress warn on track", foreground: "--color-progress-warn", background: "--color-track", kind: "graphic", minimum: 3 },
  { name: "progress bad on track", foreground: "--color-progress-bad", background: "--color-track", kind: "graphic", minimum: 3 },
  { name: "progress track boundary on surface", foreground: "--color-border-control", background: "--color-surface", kind: "boundary", minimum: 3 },
  // Chat status dots (src/features/chat/parts/StatusDot): the word is always beside them; each also differs in shape.
  { name: "status online dot on surface", foreground: "--color-pill-good-text", background: "--color-surface", kind: "graphic", minimum: 3 },
  { name: "status away dot on surface", foreground: "--color-progress-warn", background: "--color-surface", kind: "graphic", minimum: 3 },
  { name: "status offline ring on surface", foreground: "--color-border-control", background: "--color-surface", kind: "graphic", minimum: 3 },
];

/** The dark side menu: every text, the current item's bar and the focus ring on each background they appear on. */
export const menuPairs: readonly ContrastPair[] = [
  { name: "menu link on menu", foreground: "--color-menu-text", background: "--color-menu-bg", kind: "text", minimum: 4.5 },
  { name: "menu product name on menu", foreground: "--color-menu-text-strong", background: "--color-menu-bg", kind: "text", minimum: 4.5 },
  { name: "menu signed-in email on menu", foreground: "--color-menu-text-strong", background: "--color-menu-bg", kind: "text", minimum: 4.5 },
  { name: "menu muted text on menu", foreground: "--color-menu-text-muted", background: "--color-menu-bg", kind: "text", minimum: 4.5 },
  { name: "menu link on hover", foreground: "--color-menu-current-text", background: "--color-menu-hover-bg", kind: "text", minimum: 4.5 },
  { name: "menu current item text", foreground: "--color-menu-current-text", background: "--color-menu-current-bg", kind: "text", minimum: 4.5 },
  { name: "menu current item bar", foreground: "--color-menu-current-marker", background: "--color-menu-current-bg", kind: "graphic", minimum: 3 },
  { name: "menu current item bar on menu", foreground: "--color-menu-current-marker", background: "--color-menu-bg", kind: "graphic", minimum: 3 },
  { name: "menu focus ring on menu", foreground: "--color-menu-focus", background: "--color-menu-bg", kind: "boundary", minimum: 3 },
  { name: "menu focus ring on current item", foreground: "--color-menu-focus", background: "--color-menu-current-bg", kind: "boundary", minimum: 3 },
  { name: "menu focus ring on hover", foreground: "--color-menu-focus", background: "--color-menu-hover-bg", kind: "boundary", minimum: 3 },
  { name: "sign-out button edge on menu", foreground: "--color-surface", background: "--color-menu-bg", kind: "boundary", minimum: 3 },
];

export const contrastPairs: readonly ContrastPair[] = [...basePairs, ...pillPairs, ...bannerPairs, ...menuPairs];
