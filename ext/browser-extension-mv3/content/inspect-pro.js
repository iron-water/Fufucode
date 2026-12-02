"use strict";
(() => {
  // src/shared/selectors.ts
  function cssEscapeIdent(value) {
    if (!value) return "";
    if (typeof CSS !== "undefined" && typeof CSS.escape === "function") {
      return CSS.escape(value);
    }
    return value.replace(/([^a-zA-Z0-9_-])/g, "\\$1");
  }
  function cssQuoteAttr(value) {
    return value.replace(/\\/g, "\\\\").replace(/"/g, '\\"');
  }
  function buildPlaywrightLocatorFromDescriptor(desc, fallbackCss) {
    const tag = desc.tagName.toLowerCase();
    if (desc.testId) {
      return `getByTestId("${cssQuoteAttr(desc.testId)}")`;
    }
    if (desc.role && desc.accessibleName) {
      return `getByRole("${cssQuoteAttr(desc.role)}", { name: "${cssQuoteAttr(desc.accessibleName.slice(0, 64))}" })`;
    }
    if (desc.ariaLabel) {
      return `getByLabel("${cssQuoteAttr(desc.ariaLabel.slice(0, 64))}")`;
    }
    if (desc.placeholder && (tag === "input" || tag === "textarea")) {
      return `getByPlaceholder("${cssQuoteAttr(desc.placeholder.slice(0, 64))}")`;
    }
    if (desc.id && !/^\d/.test(desc.id) && !/[.:[\]/\s]/.test(desc.id)) {
      return `locator("#${cssEscapeIdent(desc.id)}")`;
    }
    return `locator("${cssQuoteAttr(fallbackCss)}")`;
  }
  function buildStableCssSegment(desc) {
    const tag = desc.tagName.toLowerCase();
    if (desc.id && !/^\d/.test(desc.id) && !/^(radix|headlessui|mui|ant|el-id)-?\d/.test(desc.id)) {
      return `#${cssEscapeIdent(desc.id)}`;
    }
    if (desc.testId) {
      return `[data-testid="${cssQuoteAttr(desc.testId)}"]`;
    }
    if (desc.ariaLabel) {
      return `${tag}[aria-label="${cssQuoteAttr(desc.ariaLabel.slice(0, 60))}"]`;
    }
    if (desc.nameAttr && (tag === "input" || tag === "select" || tag === "textarea" || tag === "button")) {
      return `${tag}[name="${cssQuoteAttr(desc.nameAttr)}"]`;
    }
    const cleanClasses = (desc.classes ?? []).filter((c) => c && c.length < 40 && !/^(css|sc|jsx|tw|_|svelte|chakra)-?[a-f0-9]{4,}$/i.test(c)).slice(0, 2);
    let sel = tag;
    if (cleanClasses.length > 0) {
      sel += cleanClasses.map((c) => `.${cssEscapeIdent(c)}`).join("");
    }
    if (desc.nthOfType && desc.nthOfType > 1) {
      sel += `:nth-of-type(${desc.nthOfType})`;
    }
    return sel;
  }

  // src/shared/redaction.ts
  function redactText(input) {
    if (!input) return input;
    let out = input;
    out = out.replace(/\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*/gi, "$1 [REDACTED]");
    out = out.replace(/\b(sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{24,}|AKIA[0-9A-Z]{16})\b/g, "[REDACTED_TOKEN]");
    out = out.replace(
      /("(?:password|passwd|secret|token|apiKey|api_key|accessToken|access_token|refreshToken|authorization|cookie)"\s*:\s*")([^"]*)(")/gi,
      "$1[REDACTED]$3"
    );
    out = out.replace(/(https?:\/\/)([^/\s:@]+):([^/\s@]+)@/gi, "$1[REDACTED]:[REDACTED]@");
    return out;
  }

  // src/content/inspect-pro.ts
  (() => {
    function px(value) {
      const n = parseFloat(value);
      return Number.isFinite(n) ? Math.round(n * 100) / 100 : 0;
    }
    function computeXPath(el) {
      const segs = [];
      let cur = el;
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
    function buildFullCss(el) {
      const parts = [];
      let cur = el;
      for (let i = 0; i < 6 && cur && cur !== document.documentElement; i++, cur = cur.parentElement) {
        let nth = 1;
        let prev = cur.previousElementSibling;
        while (prev) {
          if (prev.tagName === cur.tagName) nth++;
          prev = prev.previousElementSibling;
        }
        const seg = buildStableCssSegment({
          tagName: cur.tagName,
          id: cur.id || void 0,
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
      let el = null;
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
      const htmlEl = el;
      const ariaLabel = el.getAttribute("aria-label");
      const role = el.getAttribute("role") || (el.tagName === "BUTTON" ? "button" : el.tagName === "A" ? "link" : null);
      const text = redactText((htmlEl.innerText || el.textContent || "").trim().replace(/\s+/g, " ").slice(0, 400));
      const selector = buildFullCss(el);
      const playwrightSelector = buildPlaywrightLocatorFromDescriptor(
        {
          tagName: el.tagName,
          id: htmlEl.id || void 0,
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
        flexGrid: isFlexOrGrid ? {
          display,
          flexDirection: cs.flexDirection,
          justifyContent: cs.justifyContent,
          alignItems: cs.alignItems,
          gap: cs.gap,
          gridTemplateColumns: display.includes("grid") ? cs.gridTemplateColumns : void 0,
          gridTemplateRows: display.includes("grid") ? cs.gridTemplateRows : void 0
        } : void 0,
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
})();
