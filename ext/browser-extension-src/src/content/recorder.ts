import { buildStableCssSegment } from "../shared/selectors";
import type { RecordedStep } from "../shared/protocol";

declare global {
  interface Window {
    __fufucodeRecorder?: {
      start(): void;
      stop(): void;
      isRecording(): boolean;
    };
  }
}

(() => {
  if (window.__fufucodeRecorder) return;

  const ACTIONABLE = new Set(["BUTTON", "A", "INPUT", "SELECT", "TEXTAREA", "SUMMARY", "LABEL"]);
  let active = false;
  let pendingInputTarget: HTMLElement | null = null;
  let pendingTimer: number | null = null;

  function roleFor(el: Element): string | null {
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
        const type = ((el as HTMLInputElement).type || "text").toLowerCase();
        if (type === "checkbox") return "checkbox";
        if (type === "radio") return "radio";
        if (type === "submit" || type === "button" || type === "reset") return "button";
        return "textbox";
      }
      default:
        return null;
    }
  }

  function nameFor(el: Element): string {
    const aria = el.getAttribute("aria-label");
    if (aria) return aria.trim().slice(0, 80);
    const title = el.getAttribute("title") || el.getAttribute("placeholder");
    if (title) return title.trim().slice(0, 80);
    const txt = (el as HTMLElement).innerText || el.textContent || "";
    return txt.trim().replace(/\s+/g, " ").slice(0, 80);
  }

  function selectorFor(el: Element): string {
    const parts: string[] = [];
    let cur: Element | null = el;
    for (let i = 0; i < 4 && cur && cur !== document.documentElement; i++, cur = cur.parentElement) {
      let nth = 1;
      let prev = cur.previousElementSibling;
      while (prev) {
        if (prev.tagName === cur.tagName) nth++;
        prev = prev.previousElementSibling;
      }
      const seg = buildStableCssSegment({
        tagName: cur.tagName,
        id: (cur as HTMLElement).id || undefined,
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

  function emit(step: RecordedStep) {
    chrome.runtime.sendMessage({ t: "recorder:step", step }).catch(() => {});
  }

  function flushTyping() {
    if (pendingTimer !== null) {
      clearTimeout(pendingTimer);
      pendingTimer = null;
    }
    const target = pendingInputTarget;
    pendingInputTarget = null;
    if (!target) return;
    const inp = target as HTMLInputElement;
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

  function pickClickable(target: EventTarget | null): Element | null {
    let cur = target as Element | null;
    for (let i = 0; i < 6 && cur; i++, cur = cur.parentElement) {
      if (ACTIONABLE.has(cur.tagName) || cur.hasAttribute("role") || cur.getAttribute("tabindex") === "0") {
        return cur;
      }
    }
    return target instanceof Element ? target : null;
  }

  function onClick(e: MouseEvent) {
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

  function onInput(e: Event) {
    if (!active || !e.isTrusted) return;
    const target = e.target as HTMLElement | null;
    if (!target) return;
    if (pendingInputTarget && pendingInputTarget !== target) flushTyping();
    pendingInputTarget = target;
    if (pendingTimer !== null) clearTimeout(pendingTimer);
    pendingTimer = window.setTimeout(flushTyping, 450);
  }

  function onChange(e: Event) {
    if (!active || !e.isTrusted) return;
    const target = e.target as HTMLSelectElement | HTMLInputElement | null;
    if (!target) return;
    if (target.tagName === "SELECT" || (target as HTMLInputElement).type === "checkbox" || (target as HTMLInputElement).type === "radio") {
      flushTyping();
      const val =
        (target as HTMLInputElement).type === "checkbox"
          ? String((target as HTMLInputElement).checked)
          : (target as HTMLSelectElement).value;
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

  function onSubmit(e: Event) {
    if (!active || !e.isTrusted) return;
    flushTyping();
    const form = e.target as Element | null;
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

  function onKeyDown(e: KeyboardEvent) {
    if (!active || !e.isTrusted) return;
    if (e.key === "Enter" || e.key === "Escape") {
      flushTyping();
      const el = (e.target as Element) || document.activeElement;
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
