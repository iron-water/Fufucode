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
    function collectRoots(root, out = []) {
      out.push(root);
      let els = root.querySelectorAll("*");
      for (let i = 0; i < els.length && out.length < 64; i++) {
        let el = els[i];
        if (el.tagName !== "FUFUCODE-RELAY-OVERLAY" && (el.shadowRoot && collectRoots(el.shadowRoot, out), el.tagName === "IFRAME"))
          try {
            let doc = el.contentDocument;
            doc && collectRoots(doc, out);
          } catch {
          }
      }
      return out;
    }
    function deepQuerySelectorAll(selector) {
      let out = [];
      for (let r of collectRoots(document))
        try {
          out.push(...Array.from(r.querySelectorAll(selector)));
        } catch {
        }
      return out;
    }
    function deepQuerySelector(selector) {
      for (let r of collectRoots(document))
        try {
          let hit = r.querySelector(selector);
          if (hit) return hit;
        } catch {
        }
      return null;
    }
    function deepElementFromPoint(x, y) {
      let doc = document, curX = x, curY = y;
      for (let d = 0; d < 8; d++) {
        let el = doc.elementFromPoint(curX, curY);
        if (!el || el.tagName === "FUFUCODE-RELAY-OVERLAY") return null;
        if (el.shadowRoot) {
          let inner = el.shadowRoot.elementFromPoint(curX, curY);
          if (inner && inner !== el) {
            doc = el.shadowRoot, el = inner;
            continue;
          }
        }
        if (el.tagName === "IFRAME")
          try {
            let idoc = el.contentDocument;
            if (idoc) {
              let ir = el.getBoundingClientRect();
              curX -= ir.left, curY -= ir.top, doc = idoc;
              continue;
            }
          } catch {
          }
        return el;
      }
      return null;
    }
    function describeElement(el) {
      let inp = el, text = redactText((el.getAttribute("aria-label") || el.innerText || el.textContent || inp.value || "").trim().replace(/\s+/g, " ").slice(0, 100)), type = (el.tagName === "INPUT" || el.tagName === "BUTTON") && inp.type || void 0;
      return {
        tagName: el.tagName.toLowerCase(),
        type,
        role: el.getAttribute("role"),
        text,
        selector: el.id ? `#${CSS.escape(el.id)}` : void 0,
        isSubmitLike: el.tagName === "BUTTON" && (inp.type === "submit" || !!el.closest("form")) || el.tagName === "INPUT" && inp.type === "submit"
      };
    }
    function collectState() {
      refs.clear();
      let elements = [];
      for (let el of deepQuerySelectorAll(Q)) {
        if (elements.length >= 140) break;
        let r = el.getBoundingClientRect(), cs = getComputedStyle(el);
        if (r.width <= 1 || r.height <= 1 || r.bottom < -120 || r.top > innerHeight + 120 || cs.visibility === "hidden" || cs.display === "none") continue;
        let ref = elements.length + 1;
        refs.set(ref, el);
        let inp = el, desc = describeElement(el);
        elements.push({
          ref,
          tag: desc.tagName,
          type: desc.type,
          role: desc.role,
          placeholder: el.getAttribute("placeholder") || void 0,
          name: el.getAttribute("name") || void 0,
          selector: desc.selector,
          text: desc.text,
          rect: { x: Math.round(r.left), y: Math.round(r.top), width: Math.round(r.width), height: Math.round(r.height) },
          isSubmitLike: desc.isSubmitLike,
          value: el.tagName === "SELECT" || el.tagName === "TEXTAREA" || el.tagName === "INPUT" && !/password|hidden/i.test(inp.type) ? redactText(String(inp.value ?? "").slice(0, 100)) : void 0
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
      let r = el.getBoundingClientRect(), dx = 0, dy = 0, win = el.ownerDocument.defaultView;
      for (; win && win !== window && win.frameElement; ) {
        let fr = win.frameElement.getBoundingClientRect();
        dx += fr.left, dy += fr.top, win = win.parent;
      }
      return { x: dx + r.left + r.width / 2, y: dy + r.top + r.height / 2 };
    }, resolve = (a) => (typeof a.ref == "number" ? refs.get(a.ref) : null) || (typeof a.selector == "string" && a.selector ? deepQuerySelector(a.selector) : null) || (typeof a.x == "number" && typeof a.y == "number" ? deepElementFromPoint(a.x, a.y) : null);
    function peekTarget(a) {
      let el = resolve(a);
      return el ? { found: !0, ...describeElement(el) } : { found: !1 };
    }
    async function performAction(action, a) {
      let act = action.toLowerCase();
      if (act === "state" || act === "snapshot") return { ok: !0, state: collectState() };
      if (act === "scroll") {
        let dx = +(a.deltaX ?? a.dx ?? a.x ?? 0), dy = +(a.deltaY ?? a.dy ?? a.y ?? (a.direction === "up" ? -480 : 480));
        return scrollBy({ left: dx, top: dy, behavior: "smooth" }), { ok: !0, scrollX, scrollY };
      }
      if (act === "wait") {
        let timeoutMs = Math.min(3e4, Math.max(100, Number(a.timeoutMs) || 5e3));
        if (typeof a.selector != "string" && typeof a.ref != "number")
          return await new Promise((r) => setTimeout(r, timeoutMs)), { ok: !0, waitedMs: timeoutMs };
        let deadline = Date.now() + timeoutMs;
        for (; Date.now() < deadline; ) {
          let hit = resolve(a);
          if (hit) {
            let r = hit.getBoundingClientRect();
            if (r.width > 0 && r.height > 0) return { ok: !0, found: !0, ...describeElement(hit) };
          }
          await new Promise((r) => setTimeout(r, 120));
        }
        return { ok: !1, error: `\u7B49\u5F85\u8D85\u65F6\uFF08${timeoutMs}ms\uFF09\uFF1A\u672A\u627E\u5230\u76EE\u6807\u5143\u7D20` };
      }
      if (act === "get_dom") {
        let root = (typeof a.selector == "string" && a.selector ? deepQuerySelector(a.selector) : null) || document.body || document.documentElement;
        if (!root) return { ok: !1, error: "\u9875\u9762\u5C1A\u65E0 DOM \u6839\u8282\u70B9" };
        let maxText = Math.max(200, Math.min(5e4, Number(a.maxText) || 8e3)), maxHtml = Math.max(200, Math.min(8e4, Number(a.maxHtml) || 2e4));
        return {
          ok: !0,
          url: redactUrl(location.href),
          title: document.title,
          text: redactText(root.innerText || root.textContent || "").slice(0, maxText),
          html: redactText(root.outerHTML).slice(0, maxHtml)
        };
      }
      let isKey = act === "press_key" || act === "key", el = resolve(a) || (isKey ? document.activeElement && document.activeElement !== document.body ? document.activeElement : document.body : null);
      if (!el) return { ok: !1, error: "\u672A\u627E\u5230\u76EE\u6807\u9875\u9762\u5143\u7D20\uFF0C\u8BF7\u5237\u65B0\u72B6\u6001\u3002" };
      el.scrollIntoView({ block: "center", inline: "center" });
      let pt = centerOf(el);
      if (act === "click")
        return el.focus?.(), el.dispatchEvent(new MouseEvent("mousedown", { bubbles: !0, cancelable: !0, clientX: pt.x, clientY: pt.y })), el.dispatchEvent(new MouseEvent("mouseup", { bubbles: !0, cancelable: !0, clientX: pt.x, clientY: pt.y })), el.click(), { ok: !0, point: pt, text: (el.textContent || "").trim().slice(0, 80) };
      if (act === "hover")
        return el.dispatchEvent(new MouseEvent("mouseover", { bubbles: !0, clientX: pt.x, clientY: pt.y })), el.dispatchEvent(new MouseEvent("mousemove", { bubbles: !0, clientX: pt.x, clientY: pt.y })), { ok: !0, point: pt };
      if (act === "type" || act === "fill" || act === "input") {
        let val = String(a.text ?? a.value ?? ""), shouldClear = a.clear === !0 || act === "fill" && a.clear !== !1;
        if (el.focus?.(), el.isContentEditable) {
          let cur = el.textContent ?? "";
          el.textContent = shouldClear ? val : cur + val, el.dispatchEvent(new InputEvent("input", { bubbles: !0, inputType: "insertText", data: val })), el.dispatchEvent(new Event("change", { bubbles: !0 }));
        } else {
          let inp = el, proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype, nextVal = shouldClear ? val : (inp.value ?? "") + val;
          Object.getOwnPropertyDescriptor(proto, "value")?.set?.call(inp, nextVal), el.dispatchEvent(new Event("input", { bubbles: !0 })), el.dispatchEvent(new Event("change", { bubbles: !0 }));
        }
        if (a.submit) {
          let f = el.closest("form");
          f?.requestSubmit ? f.requestSubmit() : f?.submit();
        }
        return { ok: !0, point: pt };
      }
      if (act === "select" || act === "select_option") {
        let sel = el, targetVal = String(a.value ?? ""), opts = Array.from(sel.options ?? []), hit = opts.find((o) => o.value === targetVal) || opts.find((o) => o.text.trim() === targetVal);
        return hit ? hit.selected = !0 : sel.value = targetVal, sel.dispatchEvent(new Event("input", { bubbles: !0 })), sel.dispatchEvent(new Event("change", { bubbles: !0 })), { ok: !0, point: pt, value: sel.value };
      }
      if (isKey) {
        let key = String(a.key ?? "Enter"), init = {
          key,
          bubbles: !0,
          cancelable: !0,
          ctrlKey: !!a.ctrl,
          shiftKey: !!a.shift,
          altKey: !!a.alt,
          metaKey: !!a.meta
        }, kd = new KeyboardEvent("keydown", init), dispatchOk = el.dispatchEvent(kd);
        if (el.dispatchEvent(new KeyboardEvent("keyup", init)), key === "Enter" && dispatchOk && el.tagName === "INPUT" && !a.ctrl && !a.alt && !a.meta) {
          let f = el.closest("form");
          f?.requestSubmit ? f.requestSubmit() : f?.submit();
        }
        return { ok: !0, key, point: pt };
      }
      return { ok: !1, error: `\u4E0D\u652F\u6301\u7684\u64CD\u4F5C\uFF1A${action}` };
    }
    window.__fufucodeDomAgent = { getState: collectState, peekTarget, performAction };
  })();
})();
