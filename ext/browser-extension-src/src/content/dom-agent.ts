import { redactText, redactUrl } from "../shared/redaction";

declare global {
  interface Window {
    __fufucodeDomAgent?: {
      getState(): unknown;
      performAction(action: string, args: Record<string, unknown>): Promise<unknown>;
    };
  }
}

(() => {
  if (window.__fufucodeDomAgent) return;

  const refMap = new Map<number, Element>();

  function collectState() {
    refMap.clear();
    const candidates = Array.from(
      document.querySelectorAll(
        'a[href], button, input, select, textarea, [role="button"], [role="link"], [role="menuitem"], [role="tab"], [contenteditable="true"]'
      )
    );
    const items: {
      ref: number;
      tag: string;
      type?: string;
      role?: string | null;
      text: string;
      placeholder?: string;
      name?: string;
      selector?: string;
      rect: { x: number; y: number; width: number; height: number };
      isSubmitLike?: boolean;
    }[] = [];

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
      const htmlEl = el as HTMLElement;
      const inp = el as HTMLInputElement;
      const text = redactText(
        (el.getAttribute("aria-label") || htmlEl.innerText || el.textContent || inp.value || "")
          .trim()
          .replace(/\s+/g, " ")
          .slice(0, 100)
      );
      items.push({
        ref,
        tag: el.tagName.toLowerCase(),
        type: el.tagName === "INPUT" ? inp.type || "text" : undefined,
        role: el.getAttribute("role"),
        text,
        placeholder: el.getAttribute("placeholder") || undefined,
        name: el.getAttribute("name") || undefined,
        selector: htmlEl.id ? `#${CSS.escape(htmlEl.id)}` : undefined,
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
      textPreview: redactText((document.body?.innerText || "").slice(0, 4000))
    };
  }

  function resolveTarget(args: Record<string, unknown>): Element | null {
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

  function centerOf(el: Element): { x: number; y: number } {
    const r = el.getBoundingClientRect();
    return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
  }

  async function performAction(action: string, args: Record<string, unknown>) {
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
      return { ok: false, error: "未找到目标页面元素，请重新获取页面状态或检查选择器。" };
    }

    target.scrollIntoView({ block: "center", inline: "center" });
    const pt = centerOf(target);

    if (normalized === "click") {
      (target as HTMLElement).focus?.();
      target.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, clientX: pt.x, clientY: pt.y }));
      target.dispatchEvent(new MouseEvent("mouseup", { bubbles: true, clientX: pt.x, clientY: pt.y }));
      (target as HTMLElement).click();
      return { ok: true, point: pt, text: (target.textContent || "").trim().slice(0, 80) };
    }

    if (normalized === "hover") {
      target.dispatchEvent(new MouseEvent("mouseover", { bubbles: true, clientX: pt.x, clientY: pt.y }));
      target.dispatchEvent(new MouseEvent("mousemove", { bubbles: true, clientX: pt.x, clientY: pt.y }));
      return { ok: true, point: pt };
    }

    if (normalized === "type" || normalized === "fill" || normalized === "input") {
      const text = String(args.text ?? args.value ?? "");
      const htmlEl = target as HTMLInputElement | HTMLTextAreaElement;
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
      const sel = target as HTMLSelectElement;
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

    return { ok: false, error: `DOM 代理不支持操作：${action}` };
  }

  window.__fufucodeDomAgent = { getState: collectState, performAction };
})();
