/**
 * Email bodies as HTML and back (design 5.3). The server sends an email body as `text/html` and HTML-encodes only the merge values it
 * fills in, not the text a person typed: a typed "&" or "<" would reach the customer's inbox as markup and line breaks would collapse.
 */

const entities: Record<string, string> = { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" };

/**
 * The typed text of an email as the HTML the server sends: every character HTML would read is escaped, and each line break becomes
 * `<br>` (followed by the line break itself, so the source stays readable). Merge fields (`{{customer.firstName}}`) are left alone.
 *
 * THIS ESCAPING EXISTS ONLY BECAUSE THE SERVER TREATS A FREE-TEXT EMAIL BODY AS HTML. If the server ever treats a free-text body as
 * plain text (escaping it itself), remove this function's use in the same change, or every customer gets "&amp;" for "&".
 */
export function escapeEmailText(text: string): string {
  return (
    text
      .replace(/[&<>"']/g, (c) => entities[c] ?? c)
      // A mail client collapses runs of spaces: every second space of a run (a tab counts as one) is a non-breaking one, so the
      // customer sees the spacing that was typed.
      .replace(/\t/g, " ")
      .replace(/ {2,}/g, (run) => Array.from(run, (_, i) => (i % 2 === 1 ? "&nbsp;" : " ")).join(""))
      .replace(/\r\n|\r|\n/g, "<br>\n")
  );
}

/** Elements that end a line where they close. */
const blocks = new Set(["p", "div", "li", "tr", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "table", "ul", "ol"]);

/**
 * An outbound email's body (HTML) as the text the customer reads: parsed into an inert document (`DOMParser` runs no script and loads
 * nothing), scripts and styles dropped, `<br>` and the end of each paragraph as a line break. The result is text for a React text node:
 * nothing of it is ever put into the page as HTML. Typed text escaped by `escapeEmailText` comes back exactly as typed.
 */
export function emailBodyAsText(html: string): string {
  const doc = new DOMParser().parseFromString(html, "text/html");
  const lines: string[] = [];
  let afterBreak = false;
  const walk = (node: Node) => {
    for (const child of Array.from(node.childNodes)) {
      if (child.nodeType === Node.TEXT_NODE) {
        let text = child.textContent ?? "";
        // `escapeEmailText` writes "<br>\n": the source's own break after a <br> is not a second line.
        if (afterBreak) text = text.replace(/^\r?\n/, "");
        // A non-breaking space (written by escapeEmailText to keep typed spacing) reads as the space that was typed.
        lines.push(text.replace(/\r?\n/g, " ").replace(/\u00a0/g, " "));
        afterBreak = false;
      } else if (child instanceof Element) {
        // The local name, lower-cased: an SVG or MathML element keeps the case it was written in (an SVG <script> is "script").
        const tag = child.localName.toLowerCase();
        if (tag === "script" || tag === "style" || tag === "head" || tag === "template") continue;
        if (tag === "br") {
          lines.push("\n");
          afterBreak = true;
          continue;
        }
        walk(child);
        if (blocks.has(tag)) {
          lines.push("\n");
          afterBreak = false;
        }
      }
    }
  };
  walk(doc.body);
  return lines.join("").replace(/\s+$/, "");
}
