import { describe, expect, it } from "bun:test";
import { renderSafeMarkdown } from "../src/shared/markdown";

describe("markdown, KaTeX & XSS sanitizer", () => {
  it("renders GFM, highlight.js code blocks, and KaTeX math", () => {
    const html = renderSafeMarkdown(
      "# 标题\n\n内联公式 $E = mc^2$，代码 `$HOME` 不变。\n\n```ts\nconst x: number = 1;\n```"
    );
    expect(html).toContain("<h1");
    expect(html).toContain("katex");
    expect(html).toContain("<code>$HOME</code>");
    expect(html).toContain("language-ts");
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
