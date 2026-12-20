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
  return text.replace(/[&<>"']/g, (c) => entities[c] ?? c).replace(/\r\n|\r|\n/g, "<br>\n");
}

/** Elements that end a line where they close. */
const blocks = new Set(["P", "DIV", "LI", "TR", "H1", "H2", "H3", "H4", "H5", "H6", "BLOCKQUOTE", "TABLE", "UL", "OL"]);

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
        lines.push(text.replace(/\r?\n/g, " "));
        afterBreak = false;
      } else if (child instanceof Element) {
        const tag = child.tagName;
        if (tag === "SCRIPT" || tag === "STYLE" || tag === "HEAD" || tag === "TEMPLATE") continue;
        if (tag === "BR") {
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
