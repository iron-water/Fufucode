import { buildStableCssSegment } from "../shared/selectors";
import type { RecordedStep } from "../shared/protocol";

declare global {
  interface Window { __fufucodeRecorder?: { start(): void; stop(): void }; }
}

(() => {
  if (window.__fufucodeRecorder) return;
  const ACTIONABLE = new Set(["BUTTON", "A", "INPUT", "SELECT", "TEXTAREA", "SUMMARY", "LABEL"]);
  let on = false, timer: number | null = null, pendingEl: HTMLElement | null = null;

  const roleOf = (el: Element) => el.getAttribute("role") || (
    el.tagName === "BUTTON" ? "button" : el.tagName === "A" && el.hasAttribute("href") ? "link" :
    el.tagName === "SELECT" ? "combobox" : el.tagName === "TEXTAREA" ? "textbox" :
    el.tagName === "INPUT" ? (/checkbox|radio/.test((el as HTMLInputElement).type) ? (el as HTMLInputElement).type : /submit|button|reset/.test((el as HTMLInputElement).type) ? "button" : "textbox") : null
  );
  const nameOf = (el: Element) => (el.getAttribute("aria-label") || el.getAttribute("title") || el.getAttribute("placeholder") || (el as HTMLElement).innerText || el.textContent || "").trim().replace(/\s+/g, " ").slice(0, 80);
  const selOf = (el: Element) => {
    const out: string[] = [];
    for (let c: Element | null = el, i = 0; i < 4 && c && c !== document.documentElement; i++, c = c.parentElement) {
      let nth = 1; for (let p = c.previousElementSibling; p; p = p.previousElementSibling) if (p.tagName === c.tagName) nth++;
      const s = buildStableCssSegment({ tagName: c.tagName, id: c.id || undefined, testId: c.getAttribute("data-testid"), ariaLabel: c.getAttribute("aria-label"), nameAttr: c.getAttribute("name"), classes: [...c.classList], nthOfType: nth });
      out.unshift(s); if (s.startsWith("#") || s.startsWith("[data-testid")) break;
    }
    return out.join(" > ");
  };
  const emit = (step: RecordedStep) => chrome.runtime.sendMessage({ t: "recorder:step", step }).catch(() => {});
  const targetOf = (e: Event): Element | null => {
    const path = typeof e.composedPath === "function" ? e.composedPath() : [];
    for (const node of path) {
      if (node instanceof Element && node.tagName === "FUFUCODE-RELAY-OVERLAY") return null;
    }
    const first = path[0];
    return first instanceof Element ? first : (e.target instanceof Element ? e.target : null);
  };

  const flush = () => {
    if (timer !== null) { clearTimeout(timer); timer = null; }
    const el = pendingEl; pendingEl = null; if (!el) return;
    const inp = el as HTMLInputElement;
    const secret = /password|hidden/i.test(inp.type || "");
    emit({ kind: "input", timestamp: Date.now(), url: location.href, selector: selOf(el), role: roleOf(el), name: nameOf(el), value: secret ? "[REDACTED_PASSWORD]" : String("value" in inp ? inp.value : el.textContent || "").slice(0, 500), tagName: el.tagName });
  };

  const onClick = (e: MouseEvent) => {
    if (!on || !e.isTrusted) return; flush();
    let el = targetOf(e);
    for (let i = 0; i < 6 && el && !ACTIONABLE.has(el.tagName) && !el.hasAttribute("role"); i++) el = el.parentElement;
    if (el) emit({ kind: "click", timestamp: Date.now(), url: location.href, selector: selOf(el), role: roleOf(el), name: nameOf(el), tagName: el.tagName });
  };
  const onInput = (e: Event) => {
    if (!on || !e.isTrusted) return;
    const el = targetOf(e) as HTMLElement | null; if (!el) return;
    if (pendingEl && pendingEl !== el) flush();
    pendingEl = el; if (timer) clearTimeout(timer); timer = window.setTimeout(flush, 450);
  };
  const onChange = (e: Event) => {
    if (!on || !e.isTrusted) return;
    const el = targetOf(e) as HTMLInputElement | HTMLSelectElement | null;
    if (!el || !/^(SELECT|checkbox|radio)$/.test(el.tagName === "SELECT" ? "SELECT" : el.type)) return;
    flush();
    emit({ kind: "change", timestamp: Date.now(), url: location.href, selector: selOf(el), role: roleOf(el), name: nameOf(el), value: el.type === "checkbox" ? String((el as HTMLInputElement).checked) : el.value, tagName: el.tagName });
  };
  const onSubmit = (e: Event) => { const el = targetOf(e); if (on && e.isTrusted && el) { flush(); emit({ kind: "submit", timestamp: Date.now(), url: location.href, selector: selOf(el), role: "form", name: nameOf(el), tagName: el.tagName }); } };
  const onKey = (e: KeyboardEvent) => { if (on && e.isTrusted && (e.key === "Enter" || e.key === "Escape")) { flush(); const el = targetOf(e) || document.activeElement; if (el) emit({ kind: "key", timestamp: Date.now(), url: location.href, selector: selOf(el), role: roleOf(el), name: nameOf(el), key: e.key, tagName: el.tagName }); } };

  const setActive = (next: boolean) => {
    if (on === next) return; if (!next) flush(); on = next;
    const fn = next ? document.addEventListener.bind(document) : document.removeEventListener.bind(document);
    fn("click", onClick, true); fn("input", onInput, true); fn("change", onChange, true); fn("submit", onSubmit, true); fn("keydown", onKey, true);
  };
  window.__fufucodeRecorder = { start: () => setActive(true), stop: () => setActive(false) };
  chrome.runtime.onMessage.addListener((m, _s, r) => {
    if (m?.t === "recorder:start" || m?.t === "recorder:stop") { setActive(m.t === "recorder:start"); r({ ok: true }); }
    return false;
  });
})();
