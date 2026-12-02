import { redactText, redactUrl } from "../shared/redaction";

declare global {
  interface Window {
    __fufucodeCollect?: () => { title: string; url: string; selection: string; markdown: string; devErrors: string[] };
  }
}

(() => {
  const SKIP = new Set(["SCRIPT", "STYLE", "NOSCRIPT", "SVG", "NAV", "FOOTER", "ASIDE", "IFRAME", "TEMPLATE"]);

  function scrapeDevErrorOverlays(): string[] {
    const out: string[] = [];
    document.querySelectorAll("vite-error-overlay, nextjs-portal").forEach((el) => {
      const t = el.shadowRoot?.textContent?.trim();
      if (t) out.push(`[${el.tagName.toLowerCase()}]\n${t.slice(0, 3000)}`);
    });
    const wp = document.getElementById("webpack-dev-server-client-overlay");
    if (wp) {
      try {
        const t = (wp.tagName === "IFRAME" ? (wp as HTMLIFrameElement).contentDocument?.body?.innerText : wp.textContent)?.trim();
        if (t) out.push(`[webpack-overlay]\n${t.slice(0, 3000)}`);
      } catch {
        out.push("[webpack-overlay active]");
      }
    }
    const blazor = document.getElementById("blazor-error-ui");
    if (blazor && getComputedStyle(blazor).display !== "none" && blazor.textContent?.trim()) {
      out.push(`[blazor-error]\n${blazor.textContent.trim().slice(0, 1500)}`);
    }
    return out.map(redactText);
  }

  function pickMainRoot(): Element {
    const explicit = document.querySelector("article, main, [role='main'], .markdown-body");
    if (explicit && (explicit.textContent?.trim().length ?? 0) > 180) return explicit;
    let best: Element = document.body || document.documentElement;
    let bestScore = -1;
    document.querySelectorAll("section, div, article, main").forEach((el) => {
      if (SKIP.has(el.tagName)) return;
      let score = 0;
      el.querySelectorAll(":scope > p, :scope > pre, :scope > h1, :scope > h2").forEach((c) => {
        score += Math.min(400, c.textContent?.trim().length ?? 0);
      });
      if (score > bestScore) { bestScore = score; best = el; }
    });
    return best;
  }

  function nodeToMd(node: Node, listDepth = 0): string {
    if (node.nodeType === Node.TEXT_NODE) return (node.textContent || "").replace(/\s+/g, " ");
    if (node.nodeType !== Node.ELEMENT_NODE) return "";
    const el = node as Element;
    if (SKIP.has(el.tagName) || (el as HTMLElement).hidden) return "";
    const children = (d = listDepth) => Array.from(el.childNodes).map((c) => nodeToMd(c, d)).join("");
    const tag = el.tagName;
    if (/^H[1-6]$/.test(tag)) return `\n\n${"#".repeat(+tag[1])} ${children().trim()}\n\n`;
    if (tag === "PRE") {
      const code = el.querySelector("code");
      const lang = /language-([\w-]+)/.exec(code?.className || el.className)?.[1] || "";
      return `\n\n\`\`\`${lang}\n${(code || el).textContent?.trim() || ""}\n\`\`\`\n\n`;
    }
    if (tag === "CODE") return `\`${el.textContent || ""}\``;
    if (tag === "A") {
      const href = el.getAttribute("href");
      const txt = children().trim();
      return href && !href.startsWith("javascript:") ? `[${txt || href}](${new URL(href, location.href).href})` : txt;
    }
    if (tag === "IMG") {
      const src = el.getAttribute("src");
      return src ? `![${el.getAttribute("alt") || ""}](${src})` : "";
    }
    if (tag === "STRONG" || tag === "B") return `**${children().trim()}**`;
    if (tag === "EM" || tag === "I") return `*${children().trim()}*`;
    if (tag === "BR") return "\n";
    if (tag === "HR") return "\n\n---\n\n";
    if (tag === "BLOCKQUOTE") return `\n\n${children().trim().split("\n").map((l) => `> ${l}`).join("\n")}\n\n`;
    if (tag === "UL" || tag === "OL") return `\n${children(listDepth + 1)}\n`;
    if (tag === "LI") {
      const idx = el.parentElement?.tagName === "OL" ? `${Array.from(el.parentElement.children).indexOf(el) + 1}. ` : "- ";
      return `${"  ".repeat(Math.max(0, listDepth - 1))}${idx}${children().trim()}\n`;
    }
    if (tag === "TR") {
      const cells = Array.from(el.children).map((c) => nodeToMd(c, listDepth).trim().replace(/\|/g, "\\|"));
      return `| ${cells.join(" | ")} |\n`;
    }
    if (/^(P|DIV|SECTION|ARTICLE|HEADER|TABLE)$/.test(tag)) return `\n\n${children().trim()}\n\n`;
    return children();
  }

  window.__fufucodeCollect = () => {
    const raw = nodeToMd(pickMainRoot()).replace(/\n{3,}/g, "\n\n").trim();
    return {
      title: document.title || location.hostname,
      url: redactUrl(location.href),
      selection: redactText((window.getSelection()?.toString() || "").trim()).slice(0, 12000),
      markdown: redactText(raw).slice(0, 48000),
      devErrors: scrapeDevErrorOverlays()
    };
  };
})();
