import { buildPlaywrightLocatorFromDescriptor, buildStableCssSegment } from "../shared/selectors";
import { redactText } from "../shared/redaction";
import type { InspectProResult } from "../shared/protocol";

declare global {
  interface Window {
    __fufucodeInspectPro?: (params?: { x?: number; y?: number; selector?: string }) => Omit<InspectProResult, "framework"> | null;
  }
}

(() => {
  const px = (v: string) => Math.round((parseFloat(v) || 0) * 100) / 100;
  const xpathOf = (el: Element) => {
    const segs: string[] = [];
    for (let c: Element | null = el; c?.nodeType === 1; c = c.parentElement) {
      let n = 1; for (let s = c.previousElementSibling; s; s = s.previousElementSibling) if (s.tagName === c.tagName) n++;
      segs.unshift(`${c.tagName.toLowerCase()}[${n}]`);
    }
    return "/" + segs.join("/");
  };
  const deepPoint = (x: number, y: number): Element | null => {
    let doc: Document | ShadowRoot = document;
    let lx = x, ly = y;
    for (let d = 0; d < 8; d++) {
      const hit: Element | null = doc.elementFromPoint(lx, ly);
      if (!hit || hit.tagName === "FUFUCODE-RELAY-OVERLAY") return null;
      if (hit.shadowRoot) {
        const inner = hit.shadowRoot.elementFromPoint(lx, ly);
        if (inner && inner !== hit) { doc = hit.shadowRoot; continue; }
      }
      if (hit.tagName === "IFRAME") {
        try {
          const idoc: Document | null = (hit as HTMLIFrameElement).contentDocument;
          if (idoc) {
            const ir = hit.getBoundingClientRect();
            lx -= ir.left; ly -= ir.top; doc = idoc; continue;
          }
        } catch { /* cross-origin */ }
      }
      return hit;
    }
    return null;
  };
  const globalRectOf = (el: Element) => {
    const r = el.getBoundingClientRect();
    let dx = 0, dy = 0;
    let win: Window | null = el.ownerDocument.defaultView;
    while (win && win !== window && win.frameElement) {
      const fr = win.frameElement.getBoundingClientRect();
      dx += fr.left; dy += fr.top;
      win = win.parent;
    }
    return { left: r.left + dx, top: r.top + dy, width: r.width, height: r.height };
  };
  const cssOf = (el: Element) => {
    const parts: string[] = [];
    for (let c: Element | null = el, i = 0; i < 6 && c && c !== c.ownerDocument?.documentElement; i++, c = c.parentElement) {
      let n = 1; for (let s = c.previousElementSibling; s; s = s.previousElementSibling) if (s.tagName === c.tagName) n++;
      const seg = buildStableCssSegment({ tagName: c.tagName, id: c.id || undefined, testId: c.getAttribute("data-testid") || c.getAttribute("data-test"), ariaLabel: c.getAttribute("aria-label"), nameAttr: c.getAttribute("name"), classes: [...c.classList], nthOfType: n });
      parts.unshift(seg); if (seg.startsWith("#") || seg.startsWith("[data-testid")) break;
    }
    return parts.join(" > ");
  };

  window.__fufucodeInspectPro = (p) => {
    const el = (typeof p?.x === "number" && typeof p?.y === "number" ? deepPoint(p.x, p.y) : null)
      || (p?.selector ? (() => { try { return document.querySelector(p.selector); } catch { return null; } })() : null);
    if (!el) return null;
    const r = globalRectOf(el), cs = getComputedStyle(el), ariaLabel = el.getAttribute("aria-label");
    const role = el.getAttribute("role") || (el.tagName === "BUTTON" ? "button" : el.tagName === "A" ? "link" : null);
    const text = redactText(((el as HTMLElement).innerText || el.textContent || "").trim().replace(/\s+/g, " ").slice(0, 400));
    const selector = cssOf(el);
    return {
      selector,
      playwrightSelector: buildPlaywrightLocatorFromDescriptor({ tagName: el.tagName, id: el.id || undefined, testId: el.getAttribute("data-testid") || el.getAttribute("data-test"), ariaLabel, nameAttr: el.getAttribute("name"), placeholder: el.getAttribute("placeholder"), classes: [...el.classList], role, accessibleName: ariaLabel || text.slice(0, 60) }, selector),
      xpath: xpathOf(el),
      tagName: el.tagName.toLowerCase(), id: el.id || "", classes: [...el.classList], text,
      rect: { x: Math.round(r.left * 100) / 100, y: Math.round(r.top * 100) / 100, width: Math.round(r.width * 100) / 100, height: Math.round(r.height * 100) / 100, dpr: devicePixelRatio || 1 },
      computedStyle: { display: cs.display, position: cs.position, color: cs.color, backgroundColor: cs.backgroundColor, fontFamily: cs.fontFamily, fontSize: cs.fontSize, fontWeight: cs.fontWeight, lineHeight: cs.lineHeight, borderRadius: cs.borderRadius, zIndex: cs.zIndex, opacity: cs.opacity },
      boxModel: {
        margin: [px(cs.marginTop), px(cs.marginRight), px(cs.marginBottom), px(cs.marginLeft)],
        border: [px(cs.borderTopWidth), px(cs.borderRightWidth), px(cs.borderBottomWidth), px(cs.borderLeftWidth)],
        padding: [px(cs.paddingTop), px(cs.paddingRight), px(cs.paddingBottom), px(cs.paddingLeft)],
        content: { width: Math.max(0, Math.round((r.width - px(cs.paddingLeft) - px(cs.paddingRight) - px(cs.borderLeftWidth) - px(cs.borderRightWidth)) * 100) / 100), height: Math.max(0, Math.round((r.height - px(cs.paddingTop) - px(cs.paddingBottom) - px(cs.borderTopWidth) - px(cs.borderBottomWidth)) * 100) / 100) }
      },
      flexGrid: /flex|grid/.test(cs.display) ? { display: cs.display, flexDirection: cs.flexDirection, justifyContent: cs.justifyContent, alignItems: cs.alignItems, gap: cs.gap, gridTemplateColumns: cs.display.includes("grid") ? cs.gridTemplateColumns : undefined, gridTemplateRows: cs.display.includes("grid") ? cs.gridTemplateRows : undefined } : undefined,
      aria: { role, name: ariaLabel || text.slice(0, 80), disabled: el.hasAttribute("disabled") || el.getAttribute("aria-disabled") === "true", expanded: el.getAttribute("aria-expanded"), checked: el.getAttribute("aria-checked") },
      outerHtmlSnippet: redactText(el.outerHTML.slice(0, 1400))
    };
  };
})();
