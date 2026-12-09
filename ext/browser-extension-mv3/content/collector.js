"use strict";
(() => {
  // src/shared/redaction.ts
  var SECRET_QUERY = /* @__PURE__ */ new Set([
    "token",
    "access_token",
    "id_token",
    "refresh_token",
    "api_key",
    "apikey",
    "key",
    "secret",
    "password",
    "passwd",
    "code",
    "auth",
    "signature",
    "x-amz-signature",
    "x-amz-security-token"
  ]);
  function redactText(s) {
    return s && s.replace(/\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*/gi, "$1 [REDACTED]").replace(/\b(sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{24,}|AKIA[0-9A-Z]{16})\b/g, "[REDACTED_TOKEN]").replace(/("(?:password|passwd|secret|token|apiKey|api_key|accessToken|access_token|refreshToken|authorization|cookie)"\s*:\s*")([^"]*)(")/gi, "$1[REDACTED]$3").replace(/(https?:\/\/)([^/\s:@]+):([^/\s@]+)@/gi, "$1[REDACTED]:[REDACTED]@");
  }
  function redactUrl(rawUrl) {
    if (!rawUrl) return rawUrl;
    try {
      let u = new URL(rawUrl);
      (u.username || u.password) && (u.username = u.username ? "[REDACTED]" : "", u.password = u.password ? "[REDACTED]" : "");
      for (let k of Array.from(u.searchParams.keys()))
        SECRET_QUERY.has(k.toLowerCase()) && u.searchParams.set(k, "[REDACTED]");
      return redactText(u.toString());
    } catch {
      return redactText(rawUrl);
    }
  }

  // src/content/collector.ts
  (() => {
    let SKIP = /* @__PURE__ */ new Set(["SCRIPT", "STYLE", "NOSCRIPT", "SVG", "NAV", "FOOTER", "ASIDE", "IFRAME", "TEMPLATE"]);
    function scrapeDevErrorOverlays() {
      let out = [];
      document.querySelectorAll("vite-error-overlay, nextjs-portal").forEach((el) => {
        let t = el.shadowRoot?.textContent?.trim();
        t && out.push(`[${el.tagName.toLowerCase()}]
${t.slice(0, 3e3)}`);
      });
      let wp = document.getElementById("webpack-dev-server-client-overlay");
      if (wp)
        try {
          let t = (wp.tagName === "IFRAME" ? wp.contentDocument?.body?.innerText : wp.textContent)?.trim();
          t && out.push(`[webpack-overlay]
${t.slice(0, 3e3)}`);
        } catch {
          out.push("[webpack-overlay active]");
        }
      let blazor = document.getElementById("blazor-error-ui");
      return blazor && getComputedStyle(blazor).display !== "none" && blazor.textContent?.trim() && out.push(`[blazor-error]
${blazor.textContent.trim().slice(0, 1500)}`), out.map(redactText);
    }
    function pickMainRoot() {
      let explicit = document.querySelector("article, main, [role='main'], .markdown-body");
      if (explicit && (explicit.textContent?.trim().length ?? 0) > 180) return explicit;
      let best = document.body || document.documentElement, bestScore = -1;
      return document.querySelectorAll("section, div, article, main").forEach((el) => {
        if (SKIP.has(el.tagName)) return;
        let textLen = 0, blockCount = 0;
        if (el.querySelectorAll("p, pre, h1, h2, h3").forEach((c) => {
          if (c.closest("nav, footer, aside")) return;
          let len = c.textContent?.trim().length ?? 0;
          len > 10 && (textLen += Math.min(600, len), blockCount++);
        }), !blockCount) return;
        let total = Math.max(1, el.textContent?.length ?? 1), density = textLen / total, score = textLen * (0.4 + Math.min(1, density));
        score > bestScore && (bestScore = score, best = el);
      }), best;
    }
    function nodeToMd(node, listDepth = 0) {
      if (node.nodeType === Node.TEXT_NODE) return (node.textContent || "").replace(/\s+/g, " ");
      if (node.nodeType !== Node.ELEMENT_NODE) return "";
      let el = node;
      if (SKIP.has(el.tagName) || el.hidden) return "";
      let children = (d = listDepth) => Array.from(el.childNodes).map((c) => nodeToMd(c, d)).join(""), tag = el.tagName;
      if (/^H[1-6]$/.test(tag)) return `

${"#".repeat(+tag[1])} ${children().trim()}

`;
      if (tag === "PRE") {
        let code = el.querySelector("code");
        return `

\`\`\`${/language-([\w-]+)/.exec(code?.className || el.className)?.[1] || ""}
${(code || el).textContent?.trim() || ""}
\`\`\`

`;
      }
      if (tag === "CODE") return `\`${el.textContent || ""}\``;
      if (tag === "A") {
        let href = el.getAttribute("href"), txt = children().trim();
        if (!href || href.startsWith("javascript:")) return txt;
        try {
          return `[${txt || href}](${new URL(href, location.href).href})`;
        } catch {
          return txt;
        }
      }
      if (tag === "IMG") {
        let src = el.getAttribute("src");
        return src ? `![${el.getAttribute("alt") || ""}](${src})` : "";
      }
      if (tag === "STRONG" || tag === "B") return `**${children().trim()}**`;
      if (tag === "EM" || tag === "I") return `*${children().trim()}*`;
      if (tag === "BR") return `
`;
      if (tag === "HR") return `

---

`;
      if (tag === "BLOCKQUOTE") return `

${children().trim().split(`
`).map((l) => `> ${l}`).join(`
`)}

`;
      if (tag === "UL" || tag === "OL") return `
${children(listDepth + 1)}
`;
      if (tag === "LI") {
        let idx = el.parentElement?.tagName === "OL" ? `${Array.from(el.parentElement.children).indexOf(el) + 1}. ` : "- ";
        return `${"  ".repeat(Math.max(0, listDepth - 1))}${idx}${children().trim()}
`;
      }
      if (tag === "TABLE") {
        let rows = Array.from(el.querySelectorAll("tr")).map(
          (tr) => Array.from(tr.children).map((c) => nodeToMd(c, listDepth).trim().replace(/\|/g, "\\|"))
        ).filter((r) => r.length > 0);
        if (!rows.length) return "";
        let cols = Math.max(...rows.map((r) => r.length)), pad = (r) => `| ${Array.from({ length: cols }, (_, i) => r[i] ?? "").join(" | ")} |`, sep = `| ${Array.from({ length: cols }, () => "---").join(" | ")} |`;
        return `

${[pad(rows[0]), sep, ...rows.slice(1).map(pad)].join(`
`)}

`;
      }
      return tag === "TR" ? `| ${Array.from(el.children).map((c) => nodeToMd(c, listDepth).trim().replace(/\|/g, "\\|")).join(" | ")} |
` : /^(P|DIV|SECTION|ARTICLE|HEADER)$/.test(tag) ? `

${children().trim()}

` : children();
    }
    window.__fufucodeCollect = () => {
      let raw = nodeToMd(pickMainRoot()).replace(/\n{3,}/g, `

`).trim();
      return {
        title: document.title || location.hostname,
        url: redactUrl(location.href),
        selection: redactText((window.getSelection()?.toString() || "").trim()).slice(0, 12e3),
        markdown: redactText(raw).slice(0, 48e3),
        devErrors: scrapeDevErrorOverlays()
      };
    };
  })();
})();
