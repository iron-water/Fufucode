"use strict";
(() => {
  // src/shared/selectors.ts
  var cssEscapeIdent = (v) => v ? typeof CSS < "u" && CSS.escape ? CSS.escape(v) : v.replace(/([^a-zA-Z0-9_-])/g, "\\$1") : "", q = (v) => v.replace(/\\/g, "\\\\").replace(/"/g, '\\"');
  function buildPlaywrightLocatorFromDescriptor(d, fallbackCss) {
    let tag = d.tagName.toLowerCase();
    return d.testId ? `getByTestId("${q(d.testId)}")` : d.role && d.accessibleName ? `getByRole("${q(d.role)}", { name: "${q(d.accessibleName.slice(0, 64))}" })` : d.ariaLabel ? `getByLabel("${q(d.ariaLabel.slice(0, 64))}")` : d.placeholder && (tag === "input" || tag === "textarea") ? `getByPlaceholder("${q(d.placeholder.slice(0, 64))}")` : d.id && !/^\d|[.:[\]/\s]/.test(d.id) ? `locator("#${cssEscapeIdent(d.id)}")` : `locator("${q(fallbackCss)}")`;
  }
  function buildStableCssSegment(d) {
    let tag = d.tagName.toLowerCase();
    if (d.id && !/^\d|^(radix|headlessui|mui|ant|el-id)-?\d/.test(d.id)) return `#${cssEscapeIdent(d.id)}`;
    if (d.testId) return `[data-testid="${q(d.testId)}"]`;
    if (d.ariaLabel) return `${tag}[aria-label="${q(d.ariaLabel.slice(0, 60))}"]`;
    if (d.nameAttr && /^(input|select|textarea|button)$/.test(tag)) return `${tag}[name="${q(d.nameAttr)}"]`;
    let cls = (d.classes ?? []).filter((c) => c && c.length < 40 && !/^(css|sc|jsx|tw|_|svelte|chakra)-?[a-f0-9]{4,}$/i.test(c)).slice(0, 2);
    return `${tag}${cls.map((c) => `.${cssEscapeIdent(c)}`).join("")}${d.nthOfType && d.nthOfType > 1 ? `:nth-of-type(${d.nthOfType})` : ""}`;
  }

  // src/shared/redaction.ts
  function redactText(s) {
    return s && s.replace(/\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*/gi, "$1 [REDACTED]").replace(/\b(sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{24,}|AKIA[0-9A-Z]{16})\b/g, "[REDACTED_TOKEN]").replace(/("(?:password|passwd|secret|token|apiKey|api_key|accessToken|access_token|refreshToken|authorization|cookie)"\s*:\s*")([^"]*)(")/gi, "$1[REDACTED]$3").replace(/(https?:\/\/)([^/\s:@]+):([^/\s@]+)@/gi, "$1[REDACTED]:[REDACTED]@");
  }

  // src/content/inspect-pro.ts
  (() => {
    let px = (v) => Math.round((parseFloat(v) || 0) * 100) / 100, xpathOf = (el) => {
      let segs = [];
      for (let c = el; c?.nodeType === 1; c = c.parentElement) {
        let n = 1;
        for (let s = c.previousElementSibling; s; s = s.previousElementSibling) s.tagName === c.tagName && n++;
        segs.unshift(`${c.tagName.toLowerCase()}[${n}]`);
      }
      return "/" + segs.join("/");
    }, deepPoint = (x, y) => {
      let doc = document, lx = x, ly = y;
      for (let d = 0; d < 8; d++) {
        let hit = doc.elementFromPoint(lx, ly);
        if (!hit || hit.tagName === "FUFUCODE-RELAY-OVERLAY") return null;
        if (hit.shadowRoot) {
          let inner = hit.shadowRoot.elementFromPoint(lx, ly);
          if (inner && inner !== hit) {
            doc = hit.shadowRoot;
            continue;
          }
        }
        if (hit.tagName === "IFRAME")
          try {
            let idoc = hit.contentDocument;
            if (idoc) {
              let ir = hit.getBoundingClientRect();
              lx -= ir.left, ly -= ir.top, doc = idoc;
              continue;
            }
          } catch {
          }
        return hit;
      }
      return null;
    }, globalRectOf = (el) => {
      let r = el.getBoundingClientRect(), dx = 0, dy = 0, win = el.ownerDocument.defaultView;
      for (; win && win !== window && win.frameElement; ) {
        let fr = win.frameElement.getBoundingClientRect();
        dx += fr.left, dy += fr.top, win = win.parent;
      }
      return { left: r.left + dx, top: r.top + dy, width: r.width, height: r.height };
    }, cssOf = (el) => {
      let parts = [];
      for (let c = el, i = 0; i < 6 && c && c !== c.ownerDocument?.documentElement; i++, c = c.parentElement) {
        let n = 1;
        for (let s = c.previousElementSibling; s; s = s.previousElementSibling) s.tagName === c.tagName && n++;
        let seg = buildStableCssSegment({ tagName: c.tagName, id: c.id || void 0, testId: c.getAttribute("data-testid") || c.getAttribute("data-test"), ariaLabel: c.getAttribute("aria-label"), nameAttr: c.getAttribute("name"), classes: [...c.classList], nthOfType: n });
        if (parts.unshift(seg), seg.startsWith("#") || seg.startsWith("[data-testid")) break;
      }
      return parts.join(" > ");
    };
    window.__fufucodeInspectPro = (p) => {
      let el = (typeof p?.x == "number" && typeof p?.y == "number" ? deepPoint(p.x, p.y) : null) || (p?.selector ? (() => {
        try {
          return document.querySelector(p.selector);
        } catch {
          return null;
        }
      })() : null);
      if (!el) return null;
      let r = globalRectOf(el), cs = getComputedStyle(el), ariaLabel = el.getAttribute("aria-label"), role = el.getAttribute("role") || (el.tagName === "BUTTON" ? "button" : el.tagName === "A" ? "link" : null), text = redactText((el.innerText || el.textContent || "").trim().replace(/\s+/g, " ").slice(0, 400)), selector = cssOf(el);
      return {
        selector,
        playwrightSelector: buildPlaywrightLocatorFromDescriptor({ tagName: el.tagName, id: el.id || void 0, testId: el.getAttribute("data-testid") || el.getAttribute("data-test"), ariaLabel, nameAttr: el.getAttribute("name"), placeholder: el.getAttribute("placeholder"), classes: [...el.classList], role, accessibleName: ariaLabel || text.slice(0, 60) }, selector),
        xpath: xpathOf(el),
        tagName: el.tagName.toLowerCase(),
        id: el.id || "",
        classes: [...el.classList],
        text,
        rect: { x: Math.round(r.left * 100) / 100, y: Math.round(r.top * 100) / 100, width: Math.round(r.width * 100) / 100, height: Math.round(r.height * 100) / 100, dpr: devicePixelRatio || 1 },
        computedStyle: { display: cs.display, position: cs.position, color: cs.color, backgroundColor: cs.backgroundColor, fontFamily: cs.fontFamily, fontSize: cs.fontSize, fontWeight: cs.fontWeight, lineHeight: cs.lineHeight, borderRadius: cs.borderRadius, zIndex: cs.zIndex, opacity: cs.opacity },
        boxModel: {
          margin: [px(cs.marginTop), px(cs.marginRight), px(cs.marginBottom), px(cs.marginLeft)],
          border: [px(cs.borderTopWidth), px(cs.borderRightWidth), px(cs.borderBottomWidth), px(cs.borderLeftWidth)],
          padding: [px(cs.paddingTop), px(cs.paddingRight), px(cs.paddingBottom), px(cs.paddingLeft)],
          content: { width: Math.max(0, Math.round((r.width - px(cs.paddingLeft) - px(cs.paddingRight) - px(cs.borderLeftWidth) - px(cs.borderRightWidth)) * 100) / 100), height: Math.max(0, Math.round((r.height - px(cs.paddingTop) - px(cs.paddingBottom) - px(cs.borderTopWidth) - px(cs.borderBottomWidth)) * 100) / 100) }
        },
        flexGrid: /flex|grid/.test(cs.display) ? { display: cs.display, flexDirection: cs.flexDirection, justifyContent: cs.justifyContent, alignItems: cs.alignItems, gap: cs.gap, gridTemplateColumns: cs.display.includes("grid") ? cs.gridTemplateColumns : void 0, gridTemplateRows: cs.display.includes("grid") ? cs.gridTemplateRows : void 0 } : void 0,
        aria: { role, name: ariaLabel || text.slice(0, 80), disabled: el.hasAttribute("disabled") || el.getAttribute("aria-disabled") === "true", expanded: el.getAttribute("aria-expanded"), checked: el.getAttribute("aria-checked") },
        outerHtmlSnippet: redactText(el.outerHTML.slice(0, 1400))
      };
    };
  })();
})();
