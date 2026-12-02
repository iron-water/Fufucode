import { buildPlaywrightLocatorFromDescriptor, buildStableCssSegment } from "../shared/selectors";
import { redactText } from "../shared/redaction";
import type { InspectProResult } from "../shared/protocol";

declare global {
  interface Window {
    __fufucodeInspectPro?: (params?: { x?: number; y?: number; selector?: string }) => Omit<InspectProResult, "framework"> | null;
  }
}

(() => {
  function px(value: string): number {
    const n = parseFloat(value);
    return Number.isFinite(n) ? Math.round(n * 100) / 100 : 0;
  }

  function computeXPath(el: Element): string {
    const segs: string[] = [];
    let cur: Element | null = el;
    while (cur && cur.nodeType === Node.ELEMENT_NODE) {
      let idx = 1;
      let sib = cur.previousElementSibling;
      while (sib) {
        if (sib.tagName === cur.tagName) idx++;
        sib = sib.previousElementSibling;
      }
      segs.unshift(`${cur.tagName.toLowerCase()}[${idx}]`);
      cur = cur.parentElement;
    }
    return "/" + segs.join("/");
  }

  function buildFullCss(el: Element): string {
    const parts: string[] = [];
    let cur: Element | null = el;
    for (let i = 0; i < 6 && cur && cur !== document.documentElement; i++, cur = cur.parentElement) {
      let nth = 1;
      let prev = cur.previousElementSibling;
      while (prev) {
        if (prev.tagName === cur.tagName) nth++;
        prev = prev.previousElementSibling;
      }
      const seg = buildStableCssSegment({
        tagName: cur.tagName,
        id: (cur as HTMLElement).id || undefined,
        testId: cur.getAttribute("data-testid") || cur.getAttribute("data-test"),
        ariaLabel: cur.getAttribute("aria-label"),
        nameAttr: cur.getAttribute("name"),
        classes: Array.from(cur.classList || []),
        nthOfType: nth
      });
      parts.unshift(seg);
      if (seg.startsWith("#") || seg.startsWith("[data-testid")) break;
    }
    return parts.join(" > ");
  }

  window.__fufucodeInspectPro = (params) => {
    let el: Element | null = null;
    if (params?.selector) {
      try {
        el = document.querySelector(params.selector);
      } catch {
        el = null;
      }
    }
    if (!el && typeof params?.x === "number" && typeof params?.y === "number") {
      el = document.elementFromPoint(params.x, params.y);
    }
    if (!el) return null;

    const r = el.getBoundingClientRect();
    const cs = getComputedStyle(el);
    const htmlEl = el as HTMLElement;
    const ariaLabel = el.getAttribute("aria-label");
    const role = el.getAttribute("role") || (el.tagName === "BUTTON" ? "button" : el.tagName === "A" ? "link" : null);
    const text = redactText((htmlEl.innerText || el.textContent || "").trim().replace(/\s+/g, " ").slice(0, 400));

    const selector = buildFullCss(el);
    const playwrightSelector = buildPlaywrightLocatorFromDescriptor(
      {
        tagName: el.tagName,
        id: htmlEl.id || undefined,
        testId: el.getAttribute("data-testid") || el.getAttribute("data-test") || el.getAttribute("data-cy"),
        ariaLabel,
        nameAttr: el.getAttribute("name"),
        placeholder: el.getAttribute("placeholder"),
        classes: Array.from(el.classList || []),
        role,
        accessibleName: ariaLabel || text.slice(0, 60)
      },
      selector
    );

    const display = cs.display;
    const isFlexOrGrid = display.includes("flex") || display.includes("grid");

    return {
      selector,
      playwrightSelector,
      xpath: computeXPath(el),
      tagName: el.tagName.toLowerCase(),
      id: htmlEl.id || "",
      classes: Array.from(el.classList || []),
      text,
      rect: {
        x: Math.round(r.left * 100) / 100,
        y: Math.round(r.top * 100) / 100,
        width: Math.round(r.width * 100) / 100,
        height: Math.round(r.height * 100) / 100,
        dpr: window.devicePixelRatio || 1
      },
      computedStyle: {
        display: cs.display,
        position: cs.position,
        color: cs.color,
        backgroundColor: cs.backgroundColor,
        fontFamily: cs.fontFamily,
        fontSize: cs.fontSize,
        fontWeight: cs.fontWeight,
        lineHeight: cs.lineHeight,
        borderRadius: cs.borderRadius,
        zIndex: cs.zIndex,
        opacity: cs.opacity
      },
      boxModel: {
        margin: [px(cs.marginTop), px(cs.marginRight), px(cs.marginBottom), px(cs.marginLeft)],
        border: [px(cs.borderTopWidth), px(cs.borderRightWidth), px(cs.borderBottomWidth), px(cs.borderLeftWidth)],
        padding: [px(cs.paddingTop), px(cs.paddingRight), px(cs.paddingBottom), px(cs.paddingLeft)],
        content: {
          width: Math.max(0, Math.round((r.width - px(cs.paddingLeft) - px(cs.paddingRight) - px(cs.borderLeftWidth) - px(cs.borderRightWidth)) * 100) / 100),
          height: Math.max(0, Math.round((r.height - px(cs.paddingTop) - px(cs.paddingBottom) - px(cs.borderTopWidth) - px(cs.borderBottomWidth)) * 100) / 100)
        }
      },
      flexGrid: isFlexOrGrid
        ? {
            display,
            flexDirection: cs.flexDirection,
            justifyContent: cs.justifyContent,
            alignItems: cs.alignItems,
            gap: cs.gap,
            gridTemplateColumns: display.includes("grid") ? cs.gridTemplateColumns : undefined,
            gridTemplateRows: display.includes("grid") ? cs.gridTemplateRows : undefined
          }
        : undefined,
      aria: {
        role,
        name: ariaLabel || text.slice(0, 80),
        disabled: el.hasAttribute("disabled") || el.getAttribute("aria-disabled") === "true",
        expanded: el.getAttribute("aria-expanded"),
        checked: el.getAttribute("aria-checked")
      },
      outerHtmlSnippet: redactText(el.outerHTML.slice(0, 1400))
    };
  };
})();
