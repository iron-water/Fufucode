import { describe, expect, it } from "bun:test";
import { renderSafeMarkdown, texToMathML } from "../src/shared/markdown";

describe("markdown, MathML & XSS sanitizer", () => {
  it("compiles TeX to native MathML fractions, roots, and symbols", () => {
    const ml = texToMathML("\\frac{-b + \\sqrt{\\Delta}}{2a}", true);
    expect(ml).toContain("<math");
    expect(ml).toContain("<mfrac>");
    expect(ml).toContain("<msqrt>");
    expect(ml).toContain("Δ");
  });

  it("renders GFM, syntax spans, and MathML while keeping inline code intact", () => {
    const html = renderSafeMarkdown(
      "# 标题\n\n内联公式 $E = mc^2$，代码 `$HOME` 不变。\n\n```ts\nconst x: number = 1;\n```"
    );
    expect(html).toContain("<h1");
    expect(html).toContain("<math");
    expect(html).toContain("<code>$HOME</code>");
    expect(html).toContain("hl-k");
  });

  it("strips script tags, event handlers, and javascript URIs", () => {
    const html = renderSafeMarkdown(
      `<img src=x onerror="alert(1)"><script>alert(2)</script>[click](javascript:alert(3))`
    );
    expect(html).not.toContain("<script");
    expect(html).not.toContain("onerror=");
    expect(html).not.toContain("javascript:");
  });
});
