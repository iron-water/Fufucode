import { redactText, redactUrl } from "../shared/redaction";

export interface TargetPeek {
  found: boolean;
  selector?: string;
  tagName?: string;
  type?: string;
  role?: string | null;
  text?: string;
  isSubmitLike?: boolean;
}

declare global {
  interface Window {
    __fufucodeDomAgent?: {
      getState(): unknown;
      peekTarget(args: Record<string, unknown>): TargetPeek;
      performAction(a: string, args: Record<string, unknown>): Promise<unknown>;
    };
  }
}

(() => {
  if (window.__fufucodeDomAgent) return;
  const refs = new Map<number, Element>();
  const Q = 'a[href],button,input,select,textarea,[role="button"],[role="link"],[role="menuitem"],[role="tab"],[contenteditable="true"]';

  function collectRoots(root: Document | ShadowRoot, out: (Document | ShadowRoot)[] = []) {
    out.push(root);
    const els = root.querySelectorAll("*");
    for (let i = 0; i < els.length && out.length < 64; i++) {
      const el = els[i];
      if (el.tagName === "FUFUCODE-RELAY-OVERLAY") continue;
      if (el.shadowRoot) collectRoots(el.shadowRoot, out);
      if (el.tagName === "IFRAME") {
        try {
          const doc = (el as HTMLIFrameElement).contentDocument;
          if (doc) collectRoots(doc, out);
        } catch { /* cross-origin iframe */ }
      }
    }
    return out;
  }

  function deepQuerySelectorAll(selector: string): Element[] {
    const out: Element[] = [];
    for (const r of collectRoots(document)) {
      try { out.push(...Array.from(r.querySelectorAll(selector))); } catch { /* ignore */ }
    }
    return out;
  }

  function deepQuerySelector(selector: string): Element | null {
    for (const r of collectRoots(document)) {
      try { const hit = r.querySelector(selector); if (hit) return hit; } catch { /* ignore */ }
    }
    return null;
  }

  function deepElementFromPoint(x: number, y: number): Element | null {
    let doc: Document | ShadowRoot = document;
    let curX = x, curY = y;
    for (let d = 0; d < 8; d++) {
      let el: Element | null = doc.elementFromPoint(curX, curY);
      if (!el || el.tagName === "FUFUCODE-RELAY-OVERLAY") return null;
      if (el.shadowRoot) {
        const inner = el.shadowRoot.elementFromPoint(curX, curY);
        if (inner && inner !== el) { doc = el.shadowRoot; el = inner; continue; }
      }
      if (el.tagName === "IFRAME") {
        try {
          const idoc: Document | null = (el as HTMLIFrameElement).contentDocument;
          if (idoc) {
            const ir = el.getBoundingClientRect();
            curX -= ir.left; curY -= ir.top; doc = idoc; continue;
          }
        } catch { /* cross-origin */ }
      }
      return el;
    }
    return null;
  }

  function describeElement(el: Element) {
    const inp = el as HTMLInputElement;
    const text = redactText((el.getAttribute("aria-label") || (el as HTMLElement).innerText || el.textContent || inp.value || "").trim().replace(/\s+/g, " ").slice(0, 100));
    const type = el.tagName === "INPUT" || el.tagName === "BUTTON" ? inp.type || undefined : undefined;
    return {
      tagName: el.tagName.toLowerCase(),
      type,
      role: el.getAttribute("role"),
      text,
      selector: el.id ? `#${CSS.escape(el.id)}` : undefined,
      isSubmitLike: (el.tagName === "BUTTON" && (inp.type === "submit" || Boolean(el.closest("form")))) ||
        (el.tagName === "INPUT" && inp.type === "submit")
    };
  }

  function collectState() {
    refs.clear();
    const elements: unknown[] = [];
    for (const el of deepQuerySelectorAll(Q)) {
      if (elements.length >= 140) break;
      const r = el.getBoundingClientRect(), cs = getComputedStyle(el);
      if (r.width <= 1 || r.height <= 1 || r.bottom < -120 || r.top > innerHeight + 120 || cs.visibility === "hidden" || cs.display === "none") continue;
      const ref = elements.length + 1; refs.set(ref, el);
      const inp = el as HTMLInputElement;
      const desc = describeElement(el);
      elements.push({
        ref, tag: desc.tagName, type: desc.type, role: desc.role,
        placeholder: el.getAttribute("placeholder") || undefined,
        name: el.getAttribute("name") || undefined,
        selector: desc.selector, text: desc.text,
        rect: { x: Math.round(r.left), y: Math.round(r.top), width: Math.round(r.width), height: Math.round(r.height) },
        isSubmitLike: desc.isSubmitLike,
        value: el.tagName === "SELECT" || el.tagName === "TEXTAREA" || (el.tagName === "INPUT" && !/password|hidden/i.test(inp.type))
          ? redactText(String(inp.value ?? "").slice(0, 100)) : undefined
      });
    }
    return {
      url: redactUrl(location.href), title: document.title,
      viewport: { width: innerWidth, height: innerHeight, scrollX, scrollY },
      interactiveCount: elements.length, elements, textPreview: redactText((document.body?.innerText || "").slice(0, 4000))
    };
  }

  const centerOf = (el: Element) => {
    const r = el.getBoundingClientRect();
    let dx = 0, dy = 0;
    let win: Window | null = el.ownerDocument.defaultView;
    while (win && win !== window && win.frameElement) {
      const fr = win.frameElement.getBoundingClientRect();
      dx += fr.left; dy += fr.top;
      win = win.parent;
    }
    return { x: dx + r.left + r.width / 2, y: dy + r.top + r.height / 2 };
  };

  const resolve = (a: Record<string, unknown>) =>
    (typeof a.ref === "number" ? refs.get(a.ref) : null)
    || (typeof a.selector === "string" && a.selector ? deepQuerySelector(a.selector) : null)
    || (typeof a.x === "number" && typeof a.y === "number" ? deepElementFromPoint(a.x, a.y) : null);

  function peekTarget(a: Record<string, unknown>): TargetPeek {
    const el = resolve(a);
    if (!el) return { found: false };
    return { found: true, ...describeElement(el) };
  }

  async function performAction(action: string, a: Record<string, unknown>) {
    const act = action.toLowerCase();
    if (act === "state" || act === "snapshot") return { ok: true, state: collectState() };
    if (act === "scroll") {
      const dx = +(a.deltaX ?? a.dx ?? a.x ?? 0);
      const dy = +(a.deltaY ?? a.dy ?? a.y ?? (a.direction === "up" ? -480 : 480));
      scrollBy({ left: dx, top: dy, behavior: "smooth" });
      return { ok: true, scrollX, scrollY };
    }
    if (act === "wait") {
      const timeoutMs = Math.min(30_000, Math.max(100, Number(a.timeoutMs) || 5000));
      if (typeof a.selector !== "string" && typeof a.ref !== "number") {
        await new Promise((r) => setTimeout(r, timeoutMs));
        return { ok: true, waitedMs: timeoutMs };
      }
      const deadline = Date.now() + timeoutMs;
      while (Date.now() < deadline) {
        const hit = resolve(a);
        if (hit) {
          const r = hit.getBoundingClientRect();
          if (r.width > 0 && r.height > 0) return { ok: true, found: true, ...describeElement(hit) };
        }
        await new Promise((r) => setTimeout(r, 120));
      }
      return { ok: false, error: `等待超时（${timeoutMs}ms）：未找到目标元素` };
    }
    if (act === "get_dom") {
      const root = (typeof a.selector === "string" && a.selector ? deepQuerySelector(a.selector) : null) || document.body || document.documentElement;
      if (!root) return { ok: false, error: "页面尚无 DOM 根节点" };
      const maxText = Math.max(200, Math.min(50_000, Number(a.maxText) || 8000));
      const maxHtml = Math.max(200, Math.min(80_000, Number(a.maxHtml) || 20000));
      return {
        ok: true,
        url: redactUrl(location.href),
        title: document.title,
        text: redactText((root as HTMLElement).innerText || root.textContent || "").slice(0, maxText),
        html: redactText(root.outerHTML).slice(0, maxHtml)
      };
    }

    const isKey = act === "press_key" || act === "key";
    const el = resolve(a) || (isKey ? (document.activeElement && document.activeElement !== document.body ? document.activeElement : document.body) : null);
    if (!el) return { ok: false, error: "未找到目标页面元素，请刷新状态。" };
    el.scrollIntoView({ block: "center", inline: "center" });
    const pt = centerOf(el);

    if (act === "click") {
      (el as HTMLElement).focus?.();
      el.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true, clientX: pt.x, clientY: pt.y }));
      el.dispatchEvent(new MouseEvent("mouseup", { bubbles: true, cancelable: true, clientX: pt.x, clientY: pt.y }));
      (el as HTMLElement).click();
      return { ok: true, point: pt, text: (el.textContent || "").trim().slice(0, 80) };
    }
    if (act === "hover") {
      el.dispatchEvent(new MouseEvent("mouseover", { bubbles: true, clientX: pt.x, clientY: pt.y }));
      el.dispatchEvent(new MouseEvent("mousemove", { bubbles: true, clientX: pt.x, clientY: pt.y }));
      return { ok: true, point: pt };
    }
    if (act === "type" || act === "fill" || act === "input") {
      const val = String(a.text ?? a.value ?? "");
      const shouldClear = a.clear === true || (act === "fill" && a.clear !== false);
      (el as HTMLElement).focus?.();
      if ((el as HTMLElement).isContentEditable) {
        const cur = el.textContent ?? "";
        el.textContent = shouldClear ? val : cur + val;
        el.dispatchEvent(new InputEvent("input", { bubbles: true, inputType: "insertText", data: val }));
        el.dispatchEvent(new Event("change", { bubbles: true }));
      } else {
        const inp = el as HTMLInputElement;
        const proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
        const nextVal = shouldClear ? val : (inp.value ?? "") + val;
        Object.getOwnPropertyDescriptor(proto, "value")?.set?.call(inp, nextVal);
        el.dispatchEvent(new Event("input", { bubbles: true }));
        el.dispatchEvent(new Event("change", { bubbles: true }));
      }
      if (a.submit) { const f = el.closest("form"); f?.requestSubmit ? f.requestSubmit() : f?.submit(); }
      return { ok: true, point: pt };
    }
    if (act === "select" || act === "select_option") {
      const sel = el as HTMLSelectElement;
      const targetVal = String(a.value ?? "");
      const opts = Array.from(sel.options ?? []);
      const hit = opts.find((o) => o.value === targetVal) || opts.find((o) => o.text.trim() === targetVal);
      if (hit) hit.selected = true;
      else sel.value = targetVal;
      sel.dispatchEvent(new Event("input", { bubbles: true }));
      sel.dispatchEvent(new Event("change", { bubbles: true }));
      return { ok: true, point: pt, value: sel.value };
    }
    if (isKey) {
      const key = String(a.key ?? "Enter");
      const init: KeyboardEventInit = {
        key, bubbles: true, cancelable: true,
        ctrlKey: Boolean(a.ctrl), shiftKey: Boolean(a.shift), altKey: Boolean(a.alt), metaKey: Boolean(a.meta)
      };
      const kd = new KeyboardEvent("keydown", init);
      const dispatchOk = el.dispatchEvent(kd);
      el.dispatchEvent(new KeyboardEvent("keyup", init));
      if (key === "Enter" && dispatchOk && el.tagName === "INPUT" && !a.ctrl && !a.alt && !a.meta) {
        const f = el.closest("form"); f?.requestSubmit ? f.requestSubmit() : f?.submit();
      }
      return { ok: true, key, point: pt };
    }
    return { ok: false, error: `不支持的操作：${action}` };
  }

  window.__fufucodeDomAgent = { getState: collectState, peekTarget, performAction };
})();
