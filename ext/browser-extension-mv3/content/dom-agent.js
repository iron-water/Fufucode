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

  // src/content/dom-agent.ts
  (() => {
    if (window.__fufucodeDomAgent) return;
    let refs = /* @__PURE__ */ new Map(), Q = 'a[href],button,input,select,textarea,[role="button"],[role="link"],[role="menuitem"],[role="tab"],[contenteditable="true"]';
    function collectState() {
      refs.clear();
      let elements = [];
      for (let el of document.querySelectorAll(Q)) {
        if (elements.length >= 140) break;
        let r = el.getBoundingClientRect(), cs = getComputedStyle(el);
        if (r.width <= 1 || r.height <= 1 || r.bottom < -120 || r.top > innerHeight + 120 || cs.visibility === "hidden" || cs.display === "none") continue;
        let ref = elements.length + 1;
        refs.set(ref, el);
        let inp = el;
        elements.push({
          ref,
          tag: el.tagName.toLowerCase(),
          type: el.tagName === "INPUT" ? inp.type || "text" : void 0,
          role: el.getAttribute("role"),
          placeholder: el.getAttribute("placeholder") || void 0,
          name: el.getAttribute("name") || void 0,
          selector: el.id ? `#${CSS.escape(el.id)}` : void 0,
          text: redactText((el.getAttribute("aria-label") || el.innerText || el.textContent || inp.value || "").trim().replace(/\s+/g, " ").slice(0, 100)),
          rect: { x: Math.round(r.left), y: Math.round(r.top), width: Math.round(r.width), height: Math.round(r.height) },
          isSubmitLike: el.tagName === "BUTTON" && (inp.type === "submit" || !!el.closest("form"))
        });
      }
      return {
        url: redactUrl(location.href),
        title: document.title,
        viewport: { width: innerWidth, height: innerHeight, scrollX, scrollY },
        interactiveCount: elements.length,
        elements,
        textPreview: redactText((document.body?.innerText || "").slice(0, 4e3))
      };
    }
    let centerOf = (el) => {
      let r = el.getBoundingClientRect();
      return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
    }, resolve = (a) => (typeof a.ref == "number" ? refs.get(a.ref) : null) || (typeof a.selector == "string" && a.selector ? (() => {
      try {
        return document.querySelector(a.selector);
      } catch {
        return null;
      }
    })() : null) || (typeof a.x == "number" && typeof a.y == "number" ? document.elementFromPoint(a.x, a.y) : null);
    async function performAction(action, a) {
      let act = action.toLowerCase();
      if (act === "state" || act === "snapshot") return { ok: !0, state: collectState() };
      if (act === "scroll")
        return scrollBy({ left: +(a.deltaX ?? a.dx ?? 0), top: +(a.deltaY ?? a.dy ?? (a.direction === "up" ? -480 : 480)), behavior: "smooth" }), { ok: !0, scrollY };
      let el = resolve(a);
      if (!el) return { ok: !1, error: "\u672A\u627E\u5230\u76EE\u6807\u9875\u9762\u5143\u7D20\uFF0C\u8BF7\u5237\u65B0\u72B6\u6001\u3002" };
      el.scrollIntoView({ block: "center", inline: "center" });
      let pt = centerOf(el);
      if (act === "click")
        return el.focus?.(), el.dispatchEvent(new MouseEvent("mousedown", { bubbles: !0, clientX: pt.x, clientY: pt.y })), el.dispatchEvent(new MouseEvent("mouseup", { bubbles: !0, clientX: pt.x, clientY: pt.y })), el.click(), { ok: !0, point: pt, text: (el.textContent || "").trim().slice(0, 80) };
      if (act === "hover")
        return el.dispatchEvent(new MouseEvent("mouseover", { bubbles: !0, ...pt })), { ok: !0, point: pt };
      if (act === "type" || act === "fill" || act === "input") {
        let inp = el;
        inp.focus?.();
        let proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
        if (Object.getOwnPropertyDescriptor(proto, "value")?.set?.call(inp, String(a.text ?? a.value ?? "")), el.dispatchEvent(new Event("input", { bubbles: !0 })), el.dispatchEvent(new Event("change", { bubbles: !0 })), a.submit) {
          let f = el.closest("form");
          f?.requestSubmit ? f.requestSubmit() : f?.submit();
        }
        return { ok: !0, point: pt };
      }
      if (act === "select_option")
        return el.value = String(a.value ?? ""), el.dispatchEvent(new Event("change", { bubbles: !0 })), { ok: !0, point: pt };
      if (act === "press_key" || act === "key") {
        let key = String(a.key ?? "Enter");
        return el.dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: !0 })), el.dispatchEvent(new KeyboardEvent("keyup", { key, bubbles: !0 })), { ok: !0, key, point: pt };
      }
      return { ok: !1, error: `\u4E0D\u652F\u6301\u7684\u64CD\u4F5C\uFF1A${action}` };
    }
    window.__fufucodeDomAgent = { getState: collectState, performAction };
  })();
})();
