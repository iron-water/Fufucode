import { Readability } from "@mozilla/readability";
import TurndownService from "turndown";
import { redactText, redactUrl } from "../shared/redaction";

declare global {
  interface Window {
    __fufucodeCollect?: () => {
      title: string;
      url: string;
      selection: string;
      markdown: string;
      devErrors: string[];
    };
  }
}

(() => {
  function scrapeDevErrorOverlays(): string[] {
    const errors: string[] = [];

    // Vite error overlay (uses shadow DOM)
    document.querySelectorAll("vite-error-overlay").forEach((el) => {
      const sr = el.shadowRoot;
      const msg = sr?.querySelector(".message-body, .message")?.textContent?.trim();
      const file = sr?.querySelector(".file")?.textContent?.trim();
      const stack = sr?.querySelector(".stack")?.textContent?.trim();
      const combined = [msg, file, stack].filter(Boolean).join("\n");
      if (combined) errors.push(`[Vite Error Overlay]\n${combined}`);
    });

    // Next.js error overlay
    document.querySelectorAll("nextjs-portal").forEach((el) => {
      const sr = el.shadowRoot;
      const text = sr?.textContent?.trim();
      if (text) errors.push(`[Next.js Error Overlay]\n${text.slice(0, 3000)}`);
    });

    // Webpack Dev Server overlay
    const wp = document.getElementById("webpack-dev-server-client-overlay");
    if (wp) {
      if (wp.tagName === "IFRAME") {
        try {
          const doc = (wp as HTMLIFrameElement).contentDocument;
          const t = doc?.body?.innerText?.trim();
          if (t) errors.push(`[Webpack Overlay]\n${t.slice(0, 3000)}`);
        } catch {
          errors.push("[Webpack Error Overlay active in cross-origin iframe]");
        }
      } else if (wp.textContent?.trim()) {
        errors.push(`[Webpack Overlay]\n${wp.textContent.trim().slice(0, 3000)}`);
      }
    }

    // Avalonia / Blazor / generic crash banner
    const blazor = document.getElementById("blazor-error-ui");
    if (blazor && getComputedStyle(blazor).display !== "none" && blazor.textContent?.trim()) {
      errors.push(`[Wasm Error Banner]\n${blazor.textContent.trim().slice(0, 1500)}`);
    }

    return errors.map((e) => redactText(e));
  }

  function extractCleanMarkdown(): { title: string; markdown: string } {
    const turndown = new TurndownService({
      headingStyle: "atx",
      codeBlockStyle: "fenced",
      bulletListMarker: "-"
    });
    turndown.remove(["script", "style", "noscript"]);
    turndown.addRule("stripSvg", {
      filter: (node) => node.nodeName.toLowerCase() === "svg",
      replacement: () => ""
    });

    try {
      const cloned = document.cloneNode(true) as Document;
      const article = new Readability(cloned).parse();
      if (article?.content) {
        const md = turndown.turndown(article.content).trim();
        return {
          title: article.title || document.title || location.hostname,
          markdown: redactText(md).slice(0, 48000)
        };
      }
    } catch {
      // Fallback to visible main/body
    }

    const root = document.querySelector("main, article, [role='main']") || document.body;
    const md = root ? turndown.turndown(root.innerHTML).trim() : document.body?.innerText?.trim() || "";
    return {
      title: document.title || location.hostname,
      markdown: redactText(md).slice(0, 48000)
    };
  }

  window.__fufucodeCollect = () => {
    const selection = redactText((window.getSelection()?.toString() || "").trim()).slice(0, 12000);
    const extracted = extractCleanMarkdown();
    const devErrors = scrapeDevErrorOverlays();
    return {
      title: extracted.title,
      url: redactUrl(location.href),
      selection,
      markdown: extracted.markdown,
      devErrors
    };
  };
})();
