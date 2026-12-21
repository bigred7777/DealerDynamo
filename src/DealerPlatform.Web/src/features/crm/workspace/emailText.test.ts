import { describe, expect, it } from "vitest";
import { emailBodyAsText, escapeEmailText } from "./emailText";

describe("escapeEmailText", () => {
  it("escapes what HTML would read and keeps line breaks as <br>", () => {
    expect(escapeEmailText('Hi Jordan & family,\n<script>alert("x")</script>\n\nSee you at 5 > 4')).toBe(
      "Hi Jordan &amp; family,<br>\n&lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt;<br>\n<br>\nSee you at 5 &gt; 4",
    );
  });

  it("leaves merge fields as they are, for the server to fill in", () => {
    expect(escapeEmailText("Hello {{customer.firstName}}")).toBe("Hello {{customer.firstName}}");
  });

  it("keeps typed spacing: every second space of a run is non-breaking, a tab is a space", () => {
    expect(escapeEmailText("a  b   c\td")).toBe("a &nbsp;b &nbsp; c d");
    expect(escapeEmailText("one space")).toBe("one space");
  });

  it("treats a Windows line break as one break", () => {
    expect(escapeEmailText("one\r\ntwo")).toBe("one<br>\ntwo");
  });
});

describe("emailBodyAsText", () => {
  it("shows what was typed back exactly as typed", () => {
    const typed = 'Hi Jordan & family,\n<script>alert("x")</script>\n\nSee you at 5 > 4';
    expect(emailBodyAsText(escapeEmailText(typed))).toBe(typed);
    expect(emailBodyAsText(escapeEmailText("Price:    $20,000"))).toBe("Price:    $20,000");
  });

  it("drops an SVG script or style, whatever its case", () => {
    expect(emailBodyAsText("<p>Hello</p><svg><script>alert(1)</script><style>p{}</style></svg>")).toBe("Hello");
  });

  it("reads a template's HTML as text, with paragraphs and breaks as lines, and runs nothing", () => {
    const text = emailBodyAsText('<p>Hello O&#39;Brien,</p><p>Your car is ready.<br>Call us.</p><img src="x" onerror="globalThis.ran = true"><script>globalThis.ran = true</script>');
    expect(text).toBe("Hello O'Brien,\nYour car is ready.\nCall us.");
    expect((globalThis as { ran?: boolean }).ran).toBeUndefined();
  });
});
