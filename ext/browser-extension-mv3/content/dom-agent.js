"use strict";
(() => {
  // src/shared/redaction.ts
  var SENSITIVE_QUERY_KEYS = /* @__PURE__ */ new Set([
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
  function redactUrl(rawUrl) {
    if (!rawUrl) return rawUrl;
    try {
      const parsed = new URL(rawUrl);
      if (parsed.username || parsed.password) {
        parsed.username = parsed.username ? "[REDACTED]" : "";
        parsed.password = parsed.password ? "[REDACTED]" : "";
      }
      for (const key of Array.from(parsed.searchParams.keys())) {
        if (SENSITIVE_QUERY_KEYS.has(key.toLowerCase())) {
          parsed.searchParams.set(key, "[REDACTED]");
        }
      }
      return redactText(parsed.toString());
    } catch {
      return redactText(rawUrl);
    }
  }

  // src/content/dom-agent.ts
  (() => {
    if (window.__fufucodeDomAgent) return;
    const refMap = /* @__PURE__ */ new Map();
    function collectState() {
      refMap.clear();
      const candidates = Array.from(
        document.querySelectorAll(
          'a[href], button, input, select, textarea, [role="button"], [role="link"], [role="menuitem"], [role="tab"], [contenteditable="true"]'
        )
      );
      const items = [];
      let idx = 1;
      for (const el of candidates) {
        if (items.length >= 140) break;
        const r = el.getBoundingClientRect();
        if (r.width <= 1 || r.height <= 1) continue;
        if (r.bottom < -120 || r.top > window.innerHeight + 120) continue;
        const cs = getComputedStyle(el);
        if (cs.visibility === "hidden" || cs.display === "none") continue;
        const ref = idx++;
        refMap.set(ref, el);
        const htmlEl = el;
        const inp = el;
        const text = redactText(
          (el.getAttribute("aria-label") || htmlEl.innerText || el.textContent || inp.value || "").trim().replace(/\s+/g, " ").slice(0, 100)
        );
        items.push({
          ref,
          tag: el.tagName.toLowerCase(),
          type: el.tagName === "INPUT" ? inp.type || "text" : void 0,
          role: el.getAttribute("role"),
          text,
          placeholder: el.getAttribute("placeholder") || void 0,
          name: el.getAttribute("name") || void 0,
          selector: htmlEl.id ? `#${CSS.escape(htmlEl.id)}` : void 0,
          rect: {
            x: Math.round(r.left),
            y: Math.round(r.top),
            width: Math.round(r.width),
            height: Math.round(r.height)
          },
          isSubmitLike: el.tagName === "BUTTON" && (inp.type === "submit" || Boolean(el.closest("form")))
        });
      }
      return {
        url: redactUrl(location.href),
        title: document.title,
        viewport: {
          width: window.innerWidth,
          height: window.innerHeight,
          scrollX: window.scrollX,
          scrollY: window.scrollY
        },
        interactiveCount: items.length,
        elements: items,
        textPreview: redactText((document.body?.innerText || "").slice(0, 4e3))
      };
    }
    function resolveTarget(args) {
      if (typeof args.ref === "number" && refMap.has(args.ref)) {
        return refMap.get(args.ref) || null;
      }
      if (typeof args.selector === "string" && args.selector.trim()) {
        try {
          return document.querySelector(args.selector);
        } catch {
          return null;
        }
      }
      if (typeof args.x === "number" && typeof args.y === "number") {
        return document.elementFromPoint(args.x, args.y);
      }
      return null;
    }
    function centerOf(el) {
      const r = el.getBoundingClientRect();
      return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
    }
    async function performAction(action, args) {
      const normalized = action.toLowerCase();
      if (normalized === "state" || normalized === "snapshot") {
        return { ok: true, state: collectState() };
      }
      if (normalized === "scroll") {
        const dx = Number(args.deltaX ?? args.dx ?? 0);
        const dy = Number(args.deltaY ?? args.dy ?? (args.direction === "up" ? -480 : 480));
        window.scrollBy({ left: dx, top: dy, behavior: "smooth" });
        return { ok: true, scrollY: window.scrollY };
      }
      const target = resolveTarget(args);
      if (!target) {
        return { ok: false, error: "\u672A\u627E\u5230\u76EE\u6807\u9875\u9762\u5143\u7D20\uFF0C\u8BF7\u91CD\u65B0\u83B7\u53D6\u9875\u9762\u72B6\u6001\u6216\u68C0\u67E5\u9009\u62E9\u5668\u3002" };
      }
      target.scrollIntoView({ block: "center", inline: "center" });
      const pt = centerOf(target);
      if (normalized === "click") {
        target.focus?.();
        target.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, clientX: pt.x, clientY: pt.y }));
        target.dispatchEvent(new MouseEvent("mouseup", { bubbles: true, clientX: pt.x, clientY: pt.y }));
        target.click();
        return { ok: true, point: pt, text: (target.textContent || "").trim().slice(0, 80) };
      }
      if (normalized === "hover") {
        target.dispatchEvent(new MouseEvent("mouseover", { bubbles: true, clientX: pt.x, clientY: pt.y }));
        target.dispatchEvent(new MouseEvent("mousemove", { bubbles: true, clientX: pt.x, clientY: pt.y }));
        return { ok: true, point: pt };
      }
      if (normalized === "type" || normalized === "fill" || normalized === "input") {
        const text = String(args.text ?? args.value ?? "");
        const htmlEl = target;
        htmlEl.focus?.();
        const proto = target.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
        const setter = Object.getOwnPropertyDescriptor(proto, "value")?.set;
        if (setter) setter.call(htmlEl, text);
        else htmlEl.value = text;
        target.dispatchEvent(new Event("input", { bubbles: true }));
        target.dispatchEvent(new Event("change", { bubbles: true }));
        if (args.submit) {
          const form = target.closest("form");
          if (form) form.requestSubmit ? form.requestSubmit() : form.submit();
        }
        return { ok: true, point: pt };
      }
      if (normalized === "select_option") {
        const sel = target;
        sel.value = String(args.value ?? "");
        sel.dispatchEvent(new Event("change", { bubbles: true }));
        return { ok: true, value: sel.value, point: pt };
      }
      if (normalized === "press_key" || normalized === "key") {
        const key = String(args.key ?? "Enter");
        target.dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: true }));
        target.dispatchEvent(new KeyboardEvent("keyup", { key, bubbles: true }));
        return { ok: true, key, point: pt };
      }
      return { ok: false, error: `DOM \u4EE3\u7406\u4E0D\u652F\u6301\u64CD\u4F5C\uFF1A${action}` };
    }
    window.__fufucodeDomAgent = { getState: collectState, performAction };
  })();
})();
