"use strict";
(() => {
  // src/shared/selectors.ts
  var cssEscapeIdent = (v) => v ? typeof CSS < "u" && CSS.escape ? CSS.escape(v) : v.replace(/([^a-zA-Z0-9_-])/g, "\\$1") : "", q = (v) => v.replace(/\\/g, "\\\\").replace(/"/g, '\\"');
  function buildStableCssSegment(d) {
    let tag = d.tagName.toLowerCase();
    if (d.id && !/^\d|^(radix|headlessui|mui|ant|el-id)-?\d/.test(d.id)) return `#${cssEscapeIdent(d.id)}`;
    if (d.testId) return `[data-testid="${q(d.testId)}"]`;
    if (d.ariaLabel) return `${tag}[aria-label="${q(d.ariaLabel.slice(0, 60))}"]`;
    if (d.nameAttr && /^(input|select|textarea|button)$/.test(tag)) return `${tag}[name="${q(d.nameAttr)}"]`;
    let cls = (d.classes ?? []).filter((c) => c && c.length < 40 && !/^(css|sc|jsx|tw|_|svelte|chakra)-?[a-f0-9]{4,}$/i.test(c)).slice(0, 2);
    return `${tag}${cls.map((c) => `.${cssEscapeIdent(c)}`).join("")}${d.nthOfType && d.nthOfType > 1 ? `:nth-of-type(${d.nthOfType})` : ""}`;
  }

  // src/content/recorder.ts
  (() => {
    if (window.__fufucodeRecorder) return;
    let ACTIONABLE = /* @__PURE__ */ new Set(["BUTTON", "A", "INPUT", "SELECT", "TEXTAREA", "SUMMARY", "LABEL"]), on = !1, timer = null, pendingEl = null, roleOf = (el) => el.getAttribute("role") || (el.tagName === "BUTTON" ? "button" : el.tagName === "A" && el.hasAttribute("href") ? "link" : el.tagName === "SELECT" ? "combobox" : el.tagName === "TEXTAREA" ? "textbox" : el.tagName === "INPUT" ? /checkbox|radio/.test(el.type) ? el.type : /submit|button|reset/.test(el.type) ? "button" : "textbox" : null), nameOf = (el) => (el.getAttribute("aria-label") || el.getAttribute("title") || el.getAttribute("placeholder") || el.innerText || el.textContent || "").trim().replace(/\s+/g, " ").slice(0, 80), selOf = (el) => {
      let out = [];
      for (let c = el, i = 0; i < 4 && c && c !== document.documentElement; i++, c = c.parentElement) {
        let nth = 1;
        for (let p = c.previousElementSibling; p; p = p.previousElementSibling) p.tagName === c.tagName && nth++;
        let s = buildStableCssSegment({ tagName: c.tagName, id: c.id || void 0, testId: c.getAttribute("data-testid"), ariaLabel: c.getAttribute("aria-label"), nameAttr: c.getAttribute("name"), classes: [...c.classList], nthOfType: nth });
        if (out.unshift(s), s.startsWith("#") || s.startsWith("[data-testid")) break;
      }
      return out.join(" > ");
    }, emit = (step) => chrome.runtime.sendMessage({ t: "recorder:step", step }).catch(() => {
    }), targetOf = (e) => {
      let path = typeof e.composedPath == "function" ? e.composedPath() : [];
      for (let node of path)
        if (node instanceof Element && node.tagName === "FUFUCODE-RELAY-OVERLAY") return null;
      let first = path[0];
      return first instanceof Element ? first : e.target instanceof Element ? e.target : null;
    }, flush = () => {
      timer !== null && (clearTimeout(timer), timer = null);
      let el = pendingEl;
      if (pendingEl = null, !el) return;
      let inp = el, secret = /password|hidden/i.test(inp.type || "");
      emit({ kind: "input", timestamp: Date.now(), url: location.href, selector: selOf(el), role: roleOf(el), name: nameOf(el), value: secret ? "[REDACTED_PASSWORD]" : String("value" in inp ? inp.value : el.textContent || "").slice(0, 500), tagName: el.tagName });
    }, onClick = (e) => {
      if (!on || !e.isTrusted) return;
      flush();
      let el = targetOf(e);
      for (let i = 0; i < 6 && el && !ACTIONABLE.has(el.tagName) && !el.hasAttribute("role"); i++) el = el.parentElement;
      el && emit({ kind: "click", timestamp: Date.now(), url: location.href, selector: selOf(el), role: roleOf(el), name: nameOf(el), tagName: el.tagName });
    }, onInput = (e) => {
      if (!on || !e.isTrusted) return;
      let el = targetOf(e);
      el && (pendingEl && pendingEl !== el && flush(), pendingEl = el, timer && clearTimeout(timer), timer = window.setTimeout(flush, 450));
    }, onChange = (e) => {
      if (!on || !e.isTrusted) return;
      let el = targetOf(e);
      !el || !/^(SELECT|checkbox|radio)$/.test(el.tagName === "SELECT" ? "SELECT" : el.type) || (flush(), emit({ kind: "change", timestamp: Date.now(), url: location.href, selector: selOf(el), role: roleOf(el), name: nameOf(el), value: el.type === "checkbox" ? String(el.checked) : el.value, tagName: el.tagName }));
    }, onSubmit = (e) => {
      let el = targetOf(e);
      on && e.isTrusted && el && (flush(), emit({ kind: "submit", timestamp: Date.now(), url: location.href, selector: selOf(el), role: "form", name: nameOf(el), tagName: el.tagName }));
    }, onKey = (e) => {
      if (on && e.isTrusted && (e.key === "Enter" || e.key === "Escape")) {
        flush();
        let el = targetOf(e) || document.activeElement;
        el && emit({ kind: "key", timestamp: Date.now(), url: location.href, selector: selOf(el), role: roleOf(el), name: nameOf(el), key: e.key, tagName: el.tagName });
      }
    }, setActive = (next) => {
      if (on === next) return;
      next || flush(), on = next;
      let fn = next ? document.addEventListener.bind(document) : document.removeEventListener.bind(document);
      fn("click", onClick, !0), fn("input", onInput, !0), fn("change", onChange, !0), fn("submit", onSubmit, !0), fn("keydown", onKey, !0);
    };
    window.__fufucodeRecorder = { start: () => setActive(!0), stop: () => setActive(!1) }, chrome.runtime.onMessage.addListener((m, _s, r) => ((m?.t === "recorder:start" || m?.t === "recorder:stop") && (setActive(m.t === "recorder:start"), r({ ok: !0 })), !1));
  })();
})();
