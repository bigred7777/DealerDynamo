import { describe, expect, it } from "vitest";
import { contrastRatio, relativeLuminance } from "./contrast";
import { basePairs, bannerPairs, contrastPairs, menuPairs, palette } from "./palette";

describe("relativeLuminance", () => {
  it("is 0 for black and 1 for white", () => {
    expect(relativeLuminance("#000000")).toBe(0);
    expect(relativeLuminance("#ffffff")).toBe(1);
  });

  it("uses the linear segment below the 0.04045 threshold", () => {
    // 0x0a / 255 = 0.0392 is below the threshold: channel / 12.92, then weighted by 0.0722 for blue.
    expect(relativeLuminance("#00000a")).toBeCloseTo((10 / 255 / 12.92) * 0.0722, 10);
  });

  it("accepts upper case and the short form", () => {
    expect(relativeLuminance("#FFF")).toBe(1);
    expect(relativeLuminance("#AbC")).toBeCloseTo(relativeLuminance("#aabbcc"), 12);
  });

  it("rejects a value that is not a hex colour", () => {
    expect(() => relativeLuminance("red")).toThrow();
    expect(() => relativeLuminance("#12345")).toThrow();
  });
});

describe("contrastRatio", () => {
  it("is 21 for black on white and 1 for a colour on itself", () => {
    expect(contrastRatio("#000000", "#ffffff")).toBeCloseTo(21, 10);
    expect(contrastRatio("#1257a6", "#1257a6")).toBe(1);
  });

  it("does not depend on the order of the colours", () => {
    expect(contrastRatio("#ffffff", "#4a5866")).toBe(contrastRatio("#4a5866", "#ffffff"));
  });

  it("matches published reference values", () => {
    // #767676 on white is the lightest grey that passes 4.5:1; #777777 just fails.
    expect(contrastRatio("#767676", "#ffffff")).toBeCloseTo(4.54, 2);
    expect(contrastRatio("#777777", "#ffffff")).toBeCloseTo(4.48, 2);
  });
});

describe("palette contrast table", () => {
  it.each(contrastPairs)("$name uses the minimum for its kind ($kind)", ({ kind, minimum }) => {
    // Text always needs 4.5:1; only pairs typed as a control boundary or a graphic may use 3:1 (WCAG 1.4.11).
    expect(minimum).toBe(kind === "text" ? 4.5 : 3);
  });

  it("has text pairs for every kind of text", () => {
    expect(contrastPairs.filter((pair) => pair.kind === "text").length).toBeGreaterThan(30);
  });

  it.each([...basePairs, ...bannerPairs, ...menuPairs])("$name meets $minimum:1", ({ foreground, background, minimum }) => {
    expect(contrastRatio(palette[foreground], palette[background])).toBeGreaterThanOrEqual(minimum);
  });
});
