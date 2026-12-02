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

  // src/content/recorder.ts
  (() => {
    if (window.__fufucodeRecorder) return;
    const ACTIONABLE = /* @__PURE__ */ new Set(["BUTTON", "A", "INPUT", "SELECT", "TEXTAREA", "SUMMARY", "LABEL"]);
    let active = false;
    let pendingInputTarget = null;
    let pendingTimer = null;
    function roleFor(el) {
      const explicit = el.getAttribute("role");
      if (explicit) return explicit;
      switch (el.tagName) {
        case "BUTTON":
          return "button";
        case "A":
          return el.hasAttribute("href") ? "link" : null;
        case "SELECT":
          return "combobox";
        case "TEXTAREA":
          return "textbox";
        case "INPUT": {
          const type = (el.type || "text").toLowerCase();
          if (type === "checkbox") return "checkbox";
          if (type === "radio") return "radio";
          if (type === "submit" || type === "button" || type === "reset") return "button";
          return "textbox";
        }
        default:
          return null;
      }
    }
    function nameFor(el) {
      const aria = el.getAttribute("aria-label");
      if (aria) return aria.trim().slice(0, 80);
      const title = el.getAttribute("title") || el.getAttribute("placeholder");
      if (title) return title.trim().slice(0, 80);
      const txt = el.innerText || el.textContent || "";
      return txt.trim().replace(/\s+/g, " ").slice(0, 80);
    }
    function selectorFor(el) {
      const parts = [];
      let cur = el;
      for (let i = 0; i < 4 && cur && cur !== document.documentElement; i++, cur = cur.parentElement) {
        let nth = 1;
        let prev = cur.previousElementSibling;
        while (prev) {
          if (prev.tagName === cur.tagName) nth++;
          prev = prev.previousElementSibling;
        }
        const seg = buildStableCssSegment({
          tagName: cur.tagName,
          id: cur.id || void 0,
          testId: cur.getAttribute("data-testid"),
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
    function emit(step) {
      chrome.runtime.sendMessage({ t: "recorder:step", step }).catch(() => {
      });
    }
    function flushTyping() {
      if (pendingTimer !== null) {
        clearTimeout(pendingTimer);
        pendingTimer = null;
      }
      const target = pendingInputTarget;
      pendingInputTarget = null;
      if (!target) return;
      const inp = target;
      const type = (inp.type || "text").toLowerCase();
      if (type === "password" || type === "hidden") {
        emit({
          kind: "input",
          timestamp: Date.now(),
          url: location.href,
          selector: selectorFor(target),
          role: roleFor(target),
          name: nameFor(target),
          value: "[REDACTED_PASSWORD]",
          tagName: target.tagName
        });
        return;
      }
      const val = "value" in inp ? inp.value : target.textContent || "";
      emit({
        kind: "input",
        timestamp: Date.now(),
        url: location.href,
        selector: selectorFor(target),
        role: roleFor(target),
        name: nameFor(target),
        value: String(val).slice(0, 500),
        tagName: target.tagName
      });
    }
    function pickClickable(target) {
      let cur = target;
      for (let i = 0; i < 6 && cur; i++, cur = cur.parentElement) {
        if (ACTIONABLE.has(cur.tagName) || cur.hasAttribute("role") || cur.getAttribute("tabindex") === "0") {
          return cur;
        }
      }
      return target instanceof Element ? target : null;
    }
    function onClick(e) {
      if (!active || !e.isTrusted) return;
      flushTyping();
      const el = pickClickable(e.target);
      if (!el) return;
      emit({
        kind: "click",
        timestamp: Date.now(),
        url: location.href,
        selector: selectorFor(el),
        role: roleFor(el),
        name: nameFor(el),
        tagName: el.tagName
      });
    }
    function onInput(e) {
      if (!active || !e.isTrusted) return;
      const target = e.target;
      if (!target) return;
      if (pendingInputTarget && pendingInputTarget !== target) flushTyping();
      pendingInputTarget = target;
      if (pendingTimer !== null) clearTimeout(pendingTimer);
      pendingTimer = window.setTimeout(flushTyping, 450);
    }
    function onChange(e) {
      if (!active || !e.isTrusted) return;
      const target = e.target;
      if (!target) return;
      if (target.tagName === "SELECT" || target.type === "checkbox" || target.type === "radio") {
        flushTyping();
        const val = target.type === "checkbox" ? String(target.checked) : target.value;
        emit({
          kind: "change",
          timestamp: Date.now(),
          url: location.href,
          selector: selectorFor(target),
          role: roleFor(target),
          name: nameFor(target),
          value: val,
          tagName: target.tagName
        });
      }
    }
    function onSubmit(e) {
      if (!active || !e.isTrusted) return;
      flushTyping();
      const form = e.target;
      if (!form) return;
      emit({
        kind: "submit",
        timestamp: Date.now(),
        url: location.href,
        selector: selectorFor(form),
        role: "form",
        name: nameFor(form),
        tagName: form.tagName
      });
    }
    function onKeyDown(e) {
      if (!active || !e.isTrusted) return;
      if (e.key === "Enter" || e.key === "Escape") {
        flushTyping();
        const el = e.target || document.activeElement;
        if (el) {
          emit({
            kind: "key",
            timestamp: Date.now(),
            url: location.href,
            selector: selectorFor(el),
            role: roleFor(el),
            name: nameFor(el),
            key: e.key,
            tagName: el.tagName
          });
        }
      }
    }
    function start() {
      if (active) return;
      active = true;
      document.addEventListener("click", onClick, true);
      document.addEventListener("input", onInput, true);
      document.addEventListener("change", onChange, true);
      document.addEventListener("submit", onSubmit, true);
      document.addEventListener("keydown", onKeyDown, true);
    }
    function stop() {
      if (!active) return;
      flushTyping();
      active = false;
      document.removeEventListener("click", onClick, true);
      document.removeEventListener("input", onInput, true);
      document.removeEventListener("change", onChange, true);
      document.removeEventListener("submit", onSubmit, true);
      document.removeEventListener("keydown", onKeyDown, true);
    }
    window.__fufucodeRecorder = { start, stop, isRecording: () => active };
    chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
      if (!msg || typeof msg.t !== "string") return false;
      if (msg.t === "recorder:start") {
        start();
        sendResponse({ ok: true });
        return false;
      }
      if (msg.t === "recorder:stop") {
        stop();
        sendResponse({ ok: true });
        return false;
      }
      return false;
    });
  })();
})();
