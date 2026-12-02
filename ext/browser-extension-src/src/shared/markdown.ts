import { Marked, Renderer } from "marked";
import hljs from "highlight.js";
import katex from "katex";
import DOMPurify from "dompurify";

function escapeHtml(raw: string): string {
  return raw
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&#39;");
}

function renderLatexExpr(expr: string, displayMode: boolean): string {
  try {
    return katex.renderToString(expr.trim(), {
      displayMode,
      throwOnError: false,
      strict: false,
      output: "html"
    });
  } catch {
    return `<code>${escapeHtml(expr)}</code>`;
  }
}

/**
 * Extracts fenced code & inline code spans so math delimiters inside code stay untouched,
 * renders $$...$$, \[...\], \(...\), and $...$ via local KaTeX, parses GFM with highlight.js,
 * and sanitizes the output HTML using DOMPurify (XSS safe even against hostile assistant output).
 */
export function renderSafeMarkdown(markdown: string): string {
  if (!markdown) return "";

  const placeholders: string[] = [];
  const protect = (html: string): string => {
    const id = `@@FUFU_MATH_${placeholders.length}@@`;
    placeholders.push(html);
    return id;
  };

  // Mask fenced code blocks and inline code first so dollar signs in shell/code remain untouched
  let source = markdown.replace(/```[\s\S]*?```|`[^`\n]+`/g, (match) => protect(match));

  // Display math: $$...$$ and \[...\]
  source = source.replace(/\$\$([\s\S]+?)\$\$/g, (_, expr: string) =>
    protect(`<div class="katex-display-wrap">${renderLatexExpr(expr, true)}</div>`)
  );
  source = source.replace(/\\\[([\s\S]+?)\\\]/g, (_, expr: string) =>
    protect(`<div class="katex-display-wrap">${renderLatexExpr(expr, true)}</div>`)
  );

  // Inline math: \(...\) and careful $...$ (skip currency like $100)
  source = source.replace(/\\\((.+?)\\\)/g, (_, expr: string) =>
    protect(renderLatexExpr(expr, false))
  );
  source = source.replace(/(^|[^\\$])\$(?!\s|\d[\d.,]*\s)([^$\n]+?)\$/g, (_, pre: string, expr: string) =>
    `${pre}${protect(renderLatexExpr(expr, false))}`
  );

  // Restore protected code spans BEFORE passing to marked; keep rendered math placeholders as HTML markers
  const restoredForMarked = source.replace(/@@FUFU_MATH_(\d+)@@/g, (_, idxStr: string) => {
    const val = placeholders[Number(idxStr)] ?? "";
    if (val.startsWith("`")) return val; // Let marked render code blocks properly
    return `@@FUFU_MATH_${idxStr}@@`;
  });

  const renderer = new Renderer();
  renderer.code = ({ text, lang }) => {
    const normalized = (lang ?? "").trim().toLowerCase();
    const valid = normalized && hljs.getLanguage(normalized) ? normalized : "";
    const highlighted = valid
      ? hljs.highlight(text, { language: valid }).value
      : hljs.highlightAuto(text).value;
    const badge = valid ? `<span class="code-lang">${escapeHtml(valid)}</span>` : "";
    return `<pre class="code-block">${badge}<code class="hljs${valid ? ` language-${escapeHtml(valid)}` : ""}">${highlighted}</code></pre>`;
  };
  renderer.link = function ({ href, title, tokens }) {
    const label = this.parser.parseInline(tokens);
    const safeHref = href && /^(https?:|mailto:|file:|chrome-extension:)/i.test(href) ? href : "#";
    const titleAttr = title ? ` title="${escapeHtml(title)}"` : "";
    return `<a href="${escapeHtml(safeHref)}"${titleAttr} target="_blank" rel="noopener noreferrer">${label}</a>`;
  };

  const marked = new Marked({ gfm: true, breaks: true, renderer });
  let html = marked.parse(restoredForMarked) as string;

  html = html.replace(/@@FUFU_MATH_(\d+)@@/g, (_, idxStr: string) => {
    const val = placeholders[Number(idxStr)] ?? "";
    return val.startsWith("`") ? escapeHtml(val) : val;
  });

  // In pure Bun DOM-less tests, DOMPurify requires global window or skip if running in bare test runner
  if (typeof window !== "undefined" && typeof DOMPurify?.sanitize === "function") {
    return DOMPurify.sanitize(html, {
      ADD_ATTR: ["target", "rel", "aria-hidden", "style"],
      FORBID_TAGS: ["script", "iframe", "object", "embed", "form", "input"]
    });
  }
  // Fallback defense for unit tests running outside DOM: strip dangerous tags & event attrs
  return html
    .replace(/<script[\s\S]*?<\/script>/gi, "")
    .replace(/<iframe[\s\S]*?<\/iframe>/gi, "")
    .replace(/\son[a-z]+\s*=\s*(['"])[\s\S]*?\1/gi, "")
    .replace(/javascript:/gi, "blocked:");
}
