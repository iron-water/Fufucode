import { buildPlaywrightLocatorFromDescriptor, buildStableCssSegment, cssEscapeIdent } from "../shared/selectors";

export interface AnnotationStroke {
  kind: "pen" | "rect" | "text";
  color: string;
  points: { x: number; y: number }[];
  text?: string;
}

declare global {
  interface Window {
    __fufucodeOverlay?: {
      showWorking(label?: string, groupLabel?: string): void;
      hideWorking(): void;
      showNeedsYou(label?: string): void;
      clearNeedsYou(): void;
      movePointer(x: number, y: number, label?: string): void;
      clickPointer(x: number, y: number, label?: string): void;
      conceal(): void;
      reveal(): void;
      startElementPick(): Promise<unknown>;
      startRegionPick(): Promise<unknown>;
    };
  }
}

(() => {
  if (window.__fufucodeOverlay) return;

  const BRAND_SVG = "data:image/svg+xml," + encodeURIComponent(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#67BDD0"/><stop offset="1" stop-color="#2E749C"/></linearGradient></defs><rect width="32" height="32" rx="8" fill="url(#g)"/><path d="M9 10l6 6-6 6M16 22h7" stroke="#fff" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round" fill="none"/></svg>'
  );

  const mk = <K extends keyof HTMLElementTagNameMap>(tag: K, cls?: string, txt?: string) => {
    const n = document.createElement(tag);
    if (cls) n.className = cls;
    if (txt !== undefined) n.textContent = txt;
    return n;
  };

  let host: HTMLElement | null = null, shadow: ShadowRoot | null = null;
  let frameEl: HTMLDivElement, barEl: HTMLDivElement, barTxt: HTMLSpanElement, grpEl: HTMLSpanElement, stopBtn: HTMLButtonElement;
  let ptrEl: HTMLDivElement, ptrChip: HTMLSpanElement, rippleEl: HTMLDivElement;
  let working = false, needsYou = false, barTop = false, curX = innerWidth / 2, curY = innerHeight / 2;
  let origIcons: { rel: string; href: string }[] | null = null, tempIcon: HTMLLinkElement | null = null;

  function ensureHost(): ShadowRoot {
    if (shadow && host?.isConnected) return shadow;
    host = document.createElement("fufucode-relay-overlay");
    host.style.cssText = "position:fixed;inset:0;z-index:2147483646;pointer-events:none;";
    shadow = host.attachShadow({ mode: "closed" });

    const style = mk("style");
    style.textContent = `
      :host{all:initial}*{box-sizing:border-box;font:500 12.5px/1.35 "Segoe UI",system-ui,sans-serif}
      .frame{position:fixed;inset:0;pointer-events:none;opacity:0;transition:opacity .18s;border:2px solid #4bbce0bf;box-shadow:inset 0 0 28px #4bbce048}
      .frame.on{opacity:1}.frame.needs{border-color:#f59e0be6;box-shadow:inset 0 0 32px #f59e0b58}
      .pill{position:fixed;left:50%;bottom:18px;transform:translateX(-50%);display:none;align-items:center;gap:8px;padding:7px 12px;border-radius:999px;background:#0f1722eb;color:#f3f7fa;border:1px solid #67bdd073;box-shadow:0 10px 28px #0006;pointer-events:auto;user-select:none;z-index:5;transition:top .2s,bottom .2s}
      .pill.show{display:inline-flex}.pill.top{bottom:auto;top:16px}
      .dot{width:8px;height:8px;border-radius:50%;background:#4bbce0;animation:p 1.6s infinite}.dot.needs{background:#f59e0b}
      @keyframes p{0%{box-shadow:0 0 0 0 #4bbce0a6}70%{box-shadow:0 0 0 7px #4bbce000}}
      .grp{font-size:11px;padding:2px 7px;border-radius:999px;background:#4bbce028;color:#8adbf3;border:1px solid #4bbce04d;display:none}
      .stop{border:0;border-radius:999px;padding:4px 10px;cursor:pointer;background:#ef444433;color:#fca5a5;font:600 11.5px/1 inherit}
      .stop:hover{background:#ef444460;color:#fff}.stop.ack{background:#4bbce047;color:#e0f7ff}
      .ptr{position:fixed;left:0;top:0;width:22px;height:22px;display:none;pointer-events:none;z-index:6;transform-origin:4px 4px}
      .ptr.show{display:block}.ptr-chip{position:absolute;left:18px;top:16px;padding:3px 7px;border-radius:6px;font:600 11px/1.2 inherit;background:#0f1722;color:#8adbf3;border:1px solid #4bbce073;white-space:nowrap}
      .ripple{position:fixed;width:14px;height:14px;border-radius:50%;pointer-events:none;border:2px solid #4bbce0;opacity:0;z-index:5}
      .bg{position:fixed;inset:0;background:#080d143d;pointer-events:auto;cursor:crosshair;z-index:20}
      .box{position:fixed;border:2px solid #4bbce0;background:#4bbce024;pointer-events:none;z-index:21}
      .tip{position:fixed;padding:5px 9px;border-radius:6px;font-size:11.5px;background:#0f1722f2;color:#e2eef5;border:1px solid #4bbce080;pointer-events:none;z-index:22;white-space:nowrap}
      .tb{position:fixed;left:50%;top:14px;transform:translateX(-50%);display:flex;gap:6px;align-items:center;padding:6px 10px;border-radius:10px;background:#0f1722f2;color:#eef6fb;border:1px solid #67bdd073;z-index:30;pointer-events:auto}
      .b{border:1px solid #fff2;background:#ffffff0f;color:#e5eef5;border-radius:6px;padding:4px 8px;cursor:pointer;font-size:12px}
      .b.on{background:#4bbce047;border-color:#4bbce0}.b.pri{background:linear-gradient(135deg,#4bbce0,#2e749c);border:0;font-weight:600}
      .in{background:#ffffff14;border:1px solid #ffffff2e;color:#fff;border-radius:6px;padding:4px 7px;width:155px;outline:none}
      svg.draw{position:fixed;inset:0;pointer-events:none;z-index:25}`;

    frameEl = mk("div", "frame");
    barEl = mk("div", "pill");
    const dot = mk("span", "dot");
    barTxt = mk("span", "", "Fufucode 正在操作…");
    grpEl = mk("span", "grp");
    stopBtn = mk("button", "stop", "停止");
    stopBtn.type = "button";
    stopBtn.onclick = (e) => {
      e.stopPropagation();
      stopBtn.classList.add("ack");
      if (needsYou) {
        stopBtn.textContent = "已打开查看…";
        chrome.runtime.sendMessage({ t: "overlay:viewConfirmRequested" }).catch(() => {});
      } else {
        stopBtn.textContent = "已发送停止…";
        chrome.runtime.sendMessage({ t: "overlay:stopRequested" }).catch(() => {});
      }
    };
    barEl.append(dot, barTxt, grpEl, stopBtn);
    barEl.addEventListener("mousemove", (e) => {
      const r = barEl.getBoundingClientRect();
      if (e.clientY >= r.top - 10 && e.clientY <= r.bottom + 10) barEl.classList.toggle("top", barTop = !barTop);
    });

    ptrEl = mk("div", "ptr");
    ptrEl.innerHTML = `<svg width="22" height="22" viewBox="0 0 24 24" fill="none"><path d="M4 3l7.2 17 2.5-6.2L20 11.2 4 3z" fill="#4BBCE0" stroke="#0F1722" stroke-width="1.8"/></svg>`;
    ptrChip = mk("span", "ptr-chip");
    ptrChip.style.display = "none";
    ptrEl.appendChild(ptrChip);
    rippleEl = mk("div", "ripple");

    shadow.append(style, frameEl, barEl, ptrEl, rippleEl);
    (document.documentElement || document.body).appendChild(host);
    return shadow;
  }

  function setFavicon(on: boolean) {
    try {
      const head = document.head || document.documentElement;
      if (!head) return;
      if (on) {
        origIcons ??= Array.from(document.querySelectorAll('link[rel*="icon"]')).map((l) => ({ rel: l.getAttribute("rel") || "icon", href: l.getAttribute("href") || "" }));
        document.querySelectorAll('link[rel*="icon"]').forEach((l) => l.remove());
        tempIcon = Object.assign(document.createElement("link"), { rel: "icon", type: "image/svg+xml", href: BRAND_SVG });
        head.appendChild(tempIcon);
      } else {
        tempIcon?.remove(); tempIcon = null;
        origIcons?.forEach((i) => head.appendChild(Object.assign(document.createElement("link"), i)));
        origIcons = null;
      }
    } catch { /* CSP */ }
  }

  function refresh() {
    ensureHost();
    const active = working || needsYou;
    frameEl.className = `frame${active ? " on" : ""}${needsYou ? " needs" : ""}`;
    barEl.querySelector(".dot")?.classList.toggle("needs", needsYou);
    barEl.classList.toggle("show", active);
    stopBtn.classList.remove("ack");
    stopBtn.textContent = needsYou ? "查看" : "停止";
    setFavicon(active);
  }

  function movePointer(tx: number, ty: number, chip?: string, click = false) {
    ensureHost();
    ptrEl.classList.add("show");
    ptrChip.textContent = chip || ""; ptrChip.style.display = chip ? "inline-block" : "none";
    const lean = Math.max(-14, Math.min(14, (tx - curX) * 0.04));
    const dur = Math.min(460, Math.max(140, Math.hypot(tx - curX, ty - curY) * 0.45));
    const anim = ptrEl.animate(
      [
        { transform: `translate3d(${curX}px,${curY}px,0) rotate(${lean}deg)` },
        { transform: `translate3d(${tx}px,${ty}px,0) rotate(0deg)` }
      ],
      { duration: dur, easing: "cubic-bezier(0.45,0.05,0.55,0.95)", fill: "forwards" }
    );
    curX = tx; curY = ty;
    if ((ty > innerHeight - 90 && !barTop) || (ty < 80 && barTop)) barEl.classList.toggle("top", barTop = !barTop);
    if (click) {
      anim.finished.then(() => {
        rippleEl.style.left = `${tx}px`; rippleEl.style.top = `${ty}px`;
        rippleEl.animate(
          [{ opacity: 0.95, transform: "translate(-50%,-50%) scale(.4)" }, { opacity: 0, transform: "translate(-50%,-50%) scale(2.8)" }],
          { duration: 420, easing: "ease-out" }
        );
      }).catch(() => {});
    }
  }

  function elementSelectorMeta(el: Element) {
    const parts: string[] = [];
    for (let cur: Element | null = el, d = 0; d < 5 && cur && cur !== document.documentElement; d++, cur = cur.parentElement) {
      let nth = 1;
      for (let p = cur.previousElementSibling; p; p = p.previousElementSibling) if (p.tagName === cur.tagName) nth++;
      const seg = buildStableCssSegment({
        tagName: cur.tagName, id: cur.id || undefined, testId: cur.getAttribute("data-testid"),
        ariaLabel: cur.getAttribute("aria-label"), nameAttr: cur.getAttribute("name"), classes: [...cur.classList], nthOfType: nth
      });
      parts.unshift(seg);
      if (seg.startsWith("#") || seg.startsWith("[data-testid")) break;
    }
    const selector = parts.join(" > ");
    return {
      selector,
      playwrightSelector: buildPlaywrightLocatorFromDescriptor({
        tagName: el.tagName, id: el.id || undefined, testId: el.getAttribute("data-testid"),
        ariaLabel: el.getAttribute("aria-label"), nameAttr: el.getAttribute("name"), placeholder: el.getAttribute("placeholder"),
        role: el.getAttribute("role"), accessibleName: el.getAttribute("aria-label") || (el.textContent || "").trim().slice(0, 50)
      }, selector)
    };
  }

  function deepPick(x: number, y: number): { el: Element; left: number; top: number; width: number; height: number } | null {
    let doc: Document | ShadowRoot = document;
    let lx = x, ly = y, dx = 0, dy = 0;
    for (let d = 0; d < 8; d++) {
      const hit: Element | null = doc.elementFromPoint(lx, ly);
      if (!hit || hit === host) return null;
      if (hit.shadowRoot) {
        const inner = hit.shadowRoot.elementFromPoint(lx, ly);
        if (inner && inner !== hit) { doc = hit.shadowRoot; continue; }
      }
      if (hit.tagName === "IFRAME") {
        try {
          const idoc: Document | null = (hit as HTMLIFrameElement).contentDocument;
          if (idoc) {
            const ir = hit.getBoundingClientRect();
            dx += ir.left; dy += ir.top; lx -= ir.left; ly -= ir.top; doc = idoc; continue;
          }
        } catch { /* cross-origin iframe stays on outer iframe rect */ }
      }
      const r = hit.getBoundingClientRect();
      return { el: hit, left: r.left + dx, top: r.top + dy, width: r.width, height: r.height };
    }
    return null;
  }

  function startElementPick() {
    const root = ensureHost();
    return new Promise((resolve) => {
      const box = mk("div", "box"), tip = mk("div", "tip", "悬停选元素，点击拾取，Esc 取消");
      root.append(box, tip);
      let last: { el: Element; left: number; top: number; width: number; height: number } | null = null;
      const done = (v: unknown) => {
        removeEventListener("mousemove", onMove, true); removeEventListener("click", onClick, true); removeEventListener("keydown", onKey, true);
        box.remove(); tip.remove(); resolve(v);
      };
      const onMove = (e: MouseEvent) => {
        const hit = deepPick(e.clientX, e.clientY);
        if (!hit) return;
        last = hit;
        Object.assign(box.style, { left: `${hit.left}px`, top: `${hit.top}px`, width: `${hit.width}px`, height: `${hit.height}px` });
        tip.textContent = `${hit.el.tagName.toLowerCase()}${hit.el.id ? "#" + cssEscapeIdent(hit.el.id) : ""} · ${Math.round(hit.width)}×${Math.round(hit.height)}`;
        tip.style.left = `${Math.min(innerWidth - 320, Math.max(8, e.clientX + 12))}px`;
        tip.style.top = `${Math.max(8, hit.top > 36 ? hit.top - 30 : hit.top + hit.height + 8)}px`;
      };
      const onClick = (e: MouseEvent) => {
        e.preventDefault(); e.stopPropagation();
        const hit = last || deepPick(e.clientX, e.clientY);
        if (!hit) return done({ cancelled: true });
        done({
          rect: { x: Math.max(0, hit.left), y: Math.max(0, hit.top), width: Math.max(1, hit.width), height: Math.max(1, hit.height), dpr: devicePixelRatio || 1, vw: innerWidth, vh: innerHeight },
          point: { x: e.clientX, y: e.clientY },
          ...elementSelectorMeta(hit.el)
        });
      };
      const onKey = (e: KeyboardEvent) => { if (e.key === "Escape") { e.preventDefault(); done({ cancelled: true }); } };
      addEventListener("mousemove", onMove, true); addEventListener("click", onClick, true); addEventListener("keydown", onKey, true);
    });
  }

  function startRegionPick() {
    const root = ensureHost();
    return new Promise((resolve) => {
      const bg = mk("div", "bg"), box = mk("div", "box"), tb = mk("div", "tb"), note = mk("input", "in");
      box.style.display = "none"; note.placeholder = "可选说明…";
      const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
      svg.setAttribute("class", "draw"); svg.setAttribute("viewBox", `0 0 ${innerWidth} ${innerHeight}`);

      let mode: "select" | "pen" | "rect" | "text" = "select", color = "#4BBCE0";
      let region: { x: number; y: number; width: number; height: number } | null = null;
      const strokes: AnnotationStroke[] = [];
      const strokeEls: SVGElement[] = [];
      const bSel = mk("button", "b on", "框选"), bPen = mk("button", "b", "画笔"), bRect = mk("button", "b", "矩形"), bTxt = mk("button", "b", "文字");
      const bCol = mk("button", "b", "蓝"), bUndo = mk("button", "b", "撤销"), bClr = mk("button", "b", "清空");
      const bFull = mk("button", "b", "全视区"), bSend = mk("button", "b pri", "发送"), bCan = mk("button", "b", "取消");
      bCol.style.color = color;
      const setMode = (m: typeof mode) => {
        mode = m;
        bSel.classList.toggle("on", m === "select");
        bPen.classList.toggle("on", m === "pen");
        bRect.classList.toggle("on", m === "rect");
        bTxt.classList.toggle("on", m === "text");
      };
      bSel.onclick = () => setMode("select"); bPen.onclick = () => setMode("pen"); bRect.onclick = () => setMode("rect"); bTxt.onclick = () => setMode("text");
      bCol.onclick = () => { const p = [["#4BBCE0", "蓝"], ["#EF4444", "红"], ["#F59E0B", "橙"]] as const; const n = p[(p.findIndex(([c]) => c === color) + 1) % 3]; color = n[0]; bCol.textContent = n[1]; bCol.style.color = color; };
      bUndo.onclick = () => { strokes.pop(); strokeEls.pop()?.remove(); };
      bClr.onclick = () => {
        strokes.length = 0;
        while (strokeEls.length) strokeEls.pop()?.remove();
        region = null; box.style.display = "none"; setMode("select");
      };
      let txtBox: HTMLInputElement | null = null;
      const done = (v: unknown) => {
        removeEventListener("mousemove", onWinMove, true);
        removeEventListener("mouseup", onWinUp, true);
        removeEventListener("keydown", onKey, true);
        txtBox?.remove(); bg.remove(); box.remove(); svg.remove(); tb.remove();
        resolve(v);
      };
      bFull.onclick = () => done({ fullViewport: true, rect: { x: 0, y: 0, width: innerWidth, height: innerHeight, dpr: devicePixelRatio || 1, vw: innerWidth, vh: innerHeight }, strokes, note: note.value.trim() || undefined });
      bSend.onclick = () => done({ fullViewport: !region, rect: { ...(region ?? { x: 0, y: 0, width: innerWidth, height: innerHeight }), dpr: devicePixelRatio || 1, vw: innerWidth, vh: innerHeight }, strokes, note: note.value.trim() || undefined });
      bCan.onclick = () => done({ cancelled: true });
      tb.append(bSel, bPen, bRect, bTxt, bCol, bUndo, bClr, note, bFull, bSend, bCan);
      root.append(bg, box, svg, tb);

      let drag = false, sx = 0, sy = 0, curS: AnnotationStroke | null = null, curEl: SVGElement | null = null;
      bg.onmousedown = (e) => {
        if (e.button !== 0) return;
        if (mode === "text") {
          txtBox?.remove();
          const tx = e.clientX, ty = e.clientY;
          const inp = mk("input", "in");
          inp.placeholder = "输入文字标注后回车…";
          Object.assign(inp.style, { position: "fixed", left: `${Math.min(innerWidth - 180, tx)}px`, top: `${Math.max(54, ty - 14)}px`, zIndex: "35", width: "170px", background: "#0f1722f5", borderColor: color });
          const commit = () => {
            const t = inp.value.trim();
            inp.remove(); txtBox = null;
            if (!t) return;
            const label = document.createElementNS("http://www.w3.org/2000/svg", "text");
            label.setAttribute("x", String(tx)); label.setAttribute("y", String(ty));
            label.setAttribute("fill", color); label.setAttribute("font-size", "14"); label.setAttribute("font-weight", "600");
            label.setAttribute("paint-order", "stroke"); label.setAttribute("stroke", "#0f1722"); label.setAttribute("stroke-width", "3");
            label.textContent = t;
            svg.appendChild(label);
            strokes.push({ kind: "text", color, points: [{ x: tx, y: ty }], text: t });
            strokeEls.push(label);
          };
          inp.onkeydown = (ke) => { if (ke.key === "Enter") { ke.preventDefault(); ke.stopPropagation(); commit(); } else if (ke.key === "Escape") { ke.preventDefault(); ke.stopPropagation(); inp.remove(); txtBox = null; } };
          inp.onblur = commit;
          root.appendChild(inp); txtBox = inp; setTimeout(() => inp.focus(), 0);
          return;
        }
        drag = true; sx = e.clientX; sy = e.clientY;
        if (mode === "select") Object.assign(box.style, { display: "block", left: `${sx}px`, top: `${sy}px`, width: "0", height: "0" });
        else {
          curS = { kind: mode, color, points: [{ x: sx, y: sy }, ...(mode === "rect" ? [{ x: sx, y: sy }] : [])] };
          curEl = document.createElementNS("http://www.w3.org/2000/svg", mode === "pen" ? "polyline" : "rect");
          curEl.setAttribute("fill", "none"); curEl.setAttribute("stroke", color); curEl.setAttribute("stroke-width", "3");
          svg.appendChild(curEl);
        }
      };
      const onWinMove = (e: MouseEvent) => {
        if (!drag) return;
        const x = Math.min(sx, e.clientX), y = Math.min(sy, e.clientY), w = Math.abs(e.clientX - sx), h = Math.abs(e.clientY - sy);
        if (mode === "select") Object.assign(box.style, { left: `${x}px`, top: `${y}px`, width: `${w}px`, height: `${h}px` });
        else if (mode === "pen" && curS && curEl) { curS.points.push({ x: e.clientX, y: e.clientY }); curEl.setAttribute("points", curS.points.map((p) => `${p.x},${p.y}`).join(" ")); }
        else if (curS && curEl) { curS.points[1] = { x: e.clientX, y: e.clientY }; curEl.setAttribute("x", String(x)); curEl.setAttribute("y", String(y)); curEl.setAttribute("width", String(w)); curEl.setAttribute("height", String(h)); }
      };
      const onWinUp = (e: MouseEvent) => {
        if (!drag) return; drag = false;
        if (mode === "select") {
          const w = Math.abs(e.clientX - sx), h = Math.abs(e.clientY - sy);
          if (w >= 12 && h >= 12) { region = { x: Math.min(sx, e.clientX), y: Math.min(sy, e.clientY), width: w, height: h }; setMode("pen"); }
          else { region = null; box.style.display = "none"; }
        } else if (curS && curEl) { strokes.push(curS); strokeEls.push(curEl); curS = null; curEl = null; }
      };
      const onKey = (e: KeyboardEvent) => {
        if (e.key === "Escape") { e.preventDefault(); done({ cancelled: true }); }
        else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "z") { e.preventDefault(); bUndo.click(); }
        else if (e.key === "Enter" && document.activeElement === note) bSend.click();
      };
      addEventListener("mousemove", onWinMove, true);
      addEventListener("mouseup", onWinUp, true);
      addEventListener("keydown", onKey, true);
    });
  }

  const api = {
    showWorking(label = "Fufucode 正在操作…", g?: string) {
      working = true; needsYou = false; ensureHost();
      barTxt.textContent = label; grpEl.textContent = g || ""; grpEl.style.display = g ? "inline-block" : "none"; refresh();
    },
    hideWorking() { working = false; ptrEl.classList.remove("show"); refresh(); },
    showNeedsYou(label = "需要你的确认") { needsYou = true; ensureHost(); barTxt.textContent = label; refresh(); },
    clearNeedsYou() { needsYou = false; refresh(); },
    movePointer: (x: number, y: number, l?: string) => movePointer(x, y, l, false),
    clickPointer: (x: number, y: number, l?: string) => movePointer(x, y, l, true),
    conceal() { if (host) Object.assign(host.style, { visibility: "hidden", opacity: "0" }); },
    reveal() { if (host) Object.assign(host.style, { visibility: "visible", opacity: "1" }); },
    startElementPick,
    startRegionPick
  };

  window.__fufucodeOverlay = api;
  chrome.runtime.onMessage.addListener((m, _s, reply) => {
    const t = m?.t;
    if (typeof t !== "string" || !t.startsWith("overlay:")) return false;
    const act = t.slice(8);
    if (act === "ping") { reply({ ok: true }); return false; }
    if (act === "conceal") { api.conceal(); requestAnimationFrame(() => requestAnimationFrame(() => reply({ ok: true }))); return true; }
    if (act === "pickElement") { api.startElementPick().then(reply); return true; }
    if (act === "pickRegion") { api.startRegionPick().then(reply); return true; }
    const syncMap: Record<string, () => void> = {
      showWorking: () => api.showWorking(m.label, m.groupLabel),
      hideWorking: () => api.hideWorking(),
      needsYou: () => api.showNeedsYou(m.label),
      clearNeedsYou: () => api.clearNeedsYou(),
      pointerMove: () => api.movePointer(m.x ?? 0, m.y ?? 0, m.label),
      pointerClick: () => api.clickPointer(m.x ?? 0, m.y ?? 0, m.label),
      reveal: () => api.reveal()
    };
    if (syncMap[act]) { syncMap[act](); reply({ ok: true }); }
    return false;
  });
})();
