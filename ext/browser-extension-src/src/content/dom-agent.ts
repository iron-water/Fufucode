import { redactText, redactUrl } from "../shared/redaction";

declare global {
  interface Window { __fufucodeDomAgent?: { getState(): unknown; performAction(a: string, args: Record<string, unknown>): Promise<unknown> }; }
}

(() => {
  if (window.__fufucodeDomAgent) return;
  const refs = new Map<number, Element>();
  const Q = 'a[href],button,input,select,textarea,[role="button"],[role="link"],[role="menuitem"],[role="tab"],[contenteditable="true"]';

  function collectState() {
    refs.clear();
    const elements: unknown[] = [];
    for (const el of document.querySelectorAll(Q)) {
      if (elements.length >= 140) break;
      const r = el.getBoundingClientRect(), cs = getComputedStyle(el);
      if (r.width <= 1 || r.height <= 1 || r.bottom < -120 || r.top > innerHeight + 120 || cs.visibility === "hidden" || cs.display === "none") continue;
      const ref = elements.length + 1; refs.set(ref, el);
      const inp = el as HTMLInputElement;
      elements.push({
        ref, tag: el.tagName.toLowerCase(), type: el.tagName === "INPUT" ? inp.type || "text" : undefined,
        role: el.getAttribute("role"), placeholder: el.getAttribute("placeholder") || undefined, name: el.getAttribute("name") || undefined,
        selector: el.id ? `#${CSS.escape(el.id)}` : undefined,
        text: redactText((el.getAttribute("aria-label") || (el as HTMLElement).innerText || el.textContent || inp.value || "").trim().replace(/\s+/g, " ").slice(0, 100)),
        rect: { x: Math.round(r.left), y: Math.round(r.top), width: Math.round(r.width), height: Math.round(r.height) },
        isSubmitLike: el.tagName === "BUTTON" && (inp.type === "submit" || Boolean(el.closest("form")))
      });
    }
    return {
      url: redactUrl(location.href), title: document.title,
      viewport: { width: innerWidth, height: innerHeight, scrollX, scrollY },
      interactiveCount: elements.length, elements, textPreview: redactText((document.body?.innerText || "").slice(0, 4000))
    };
  }

  const centerOf = (el: Element) => { const r = el.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; };
  const resolve = (a: Record<string, unknown>) =>
    (typeof a.ref === "number" ? refs.get(a.ref) : null)
    || (typeof a.selector === "string" && a.selector ? (() => { try { return document.querySelector(a.selector); } catch { return null; } })() : null)
    || (typeof a.x === "number" && typeof a.y === "number" ? document.elementFromPoint(a.x, a.y) : null);

  async function performAction(action: string, a: Record<string, unknown>) {
    const act = action.toLowerCase();
    if (act === "state" || act === "snapshot") return { ok: true, state: collectState() };
    if (act === "scroll") {
      scrollBy({ left: +(a.deltaX ?? a.dx ?? 0), top: +(a.deltaY ?? a.dy ?? (a.direction === "up" ? -480 : 480)), behavior: "smooth" });
      return { ok: true, scrollY };
    }
    const el = resolve(a);
    if (!el) return { ok: false, error: "未找到目标页面元素，请刷新状态。" };
    el.scrollIntoView({ block: "center", inline: "center" });
    const pt = centerOf(el);

    if (act === "click") {
      (el as HTMLElement).focus?.();
      el.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, clientX: pt.x, clientY: pt.y }));
      el.dispatchEvent(new MouseEvent("mouseup", { bubbles: true, clientX: pt.x, clientY: pt.y }));
      (el as HTMLElement).click();
      return { ok: true, point: pt, text: (el.textContent || "").trim().slice(0, 80) };
    }
    if (act === "hover") { el.dispatchEvent(new MouseEvent("mouseover", { bubbles: true, ...pt })); return { ok: true, point: pt }; }
    if (act === "type" || act === "fill" || act === "input") {
      const inp = el as HTMLInputElement; inp.focus?.();
      const proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
      Object.getOwnPropertyDescriptor(proto, "value")?.set?.call(inp, String(a.text ?? a.value ?? ""));
      el.dispatchEvent(new Event("input", { bubbles: true })); el.dispatchEvent(new Event("change", { bubbles: true }));
      if (a.submit) { const f = el.closest("form"); f?.requestSubmit ? f.requestSubmit() : f?.submit(); }
      return { ok: true, point: pt };
    }
    if (act === "select_option") { (el as HTMLSelectElement).value = String(a.value ?? ""); el.dispatchEvent(new Event("change", { bubbles: true })); return { ok: true, point: pt }; }
    if (act === "press_key" || act === "key") { const key = String(a.key ?? "Enter"); el.dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: true })); el.dispatchEvent(new KeyboardEvent("keyup", { key, bubbles: true })); return { ok: true, key, point: pt }; }
    return { ok: false, error: `不支持的操作：${action}` };
  }

  window.__fufucodeDomAgent = { getState: collectState, performAction };
})();
