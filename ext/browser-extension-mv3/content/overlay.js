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
  function buildPlaywrightLocatorFromDescriptor(desc, fallbackCss) {
    const tag = desc.tagName.toLowerCase();
    if (desc.testId) {
      return `getByTestId("${cssQuoteAttr(desc.testId)}")`;
    }
    if (desc.role && desc.accessibleName) {
      return `getByRole("${cssQuoteAttr(desc.role)}", { name: "${cssQuoteAttr(desc.accessibleName.slice(0, 64))}" })`;
    }
    if (desc.ariaLabel) {
      return `getByLabel("${cssQuoteAttr(desc.ariaLabel.slice(0, 64))}")`;
    }
    if (desc.placeholder && (tag === "input" || tag === "textarea")) {
      return `getByPlaceholder("${cssQuoteAttr(desc.placeholder.slice(0, 64))}")`;
    }
    if (desc.id && !/^\d/.test(desc.id) && !/[.:[\]/\s]/.test(desc.id)) {
      return `locator("#${cssEscapeIdent(desc.id)}")`;
    }
    return `locator("${cssQuoteAttr(fallbackCss)}")`;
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

  // src/content/overlay.ts
  (() => {
    if (window.__fufucodeOverlay) return;
    const HOST_TAG = "fufucode-relay-overlay";
    let host = null;
    let shadow = null;
    let frameEl = null;
    let barEl = null;
    let barTextEl = null;
    let groupBadgeEl = null;
    let stopBtnEl = null;
    let pointerEl = null;
    let pointerChipEl = null;
    let rippleEl = null;
    let working = false;
    let needsYou = false;
    let barTop = false;
    let curPointerX = window.innerWidth * 0.5;
    let curPointerY = window.innerHeight * 0.5;
    let animRaf = 0;
    let origIcons = null;
    let injectedIconEl = null;
    const BRAND_ICON_SVG = "data:image/svg+xml," + encodeURIComponent(
      `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#67BDD0"/><stop offset="1" stop-color="#2E749C"/></linearGradient></defs><rect width="32" height="32" rx="8" fill="url(#g)"/><path d="M9 10l6 6-6 6M16 22h7" stroke="#fff" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round" fill="none"/></svg>`
    );
    function ensureHost() {
      if (shadow && host?.isConnected) return shadow;
      host = document.createElement(HOST_TAG);
      host.style.cssText = "position:fixed;inset:0;z-index:2147483646;pointer-events:none;margin:0;padding:0;border:0;background:transparent;";
      shadow = host.attachShadow({ mode: "closed" });
      const style = document.createElement("style");
      style.textContent = `
      :host { all: initial; }
      * { box-sizing: border-box; font-family: "Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, sans-serif; }
      .frame {
        position: fixed; inset: 0; pointer-events: none; opacity: 0; transition: opacity .18s ease;
        border: 2px solid rgba(75, 188, 224, .75);
        box-shadow: inset 0 0 28px rgba(75, 188, 224, .28), inset 0 0 8px rgba(46, 116, 156, .35);
      }
      .frame.on { opacity: 1; }
      .frame.needs {
        border-color: rgba(245, 158, 11, .9);
        box-shadow: inset 0 0 32px rgba(245, 158, 11, .35);
      }
      .pill {
        position: fixed; left: 50%; bottom: 18px; transform: translateX(-50%);
        display: none; align-items: center; gap: 9px;
        padding: 7px 12px 7px 11px; border-radius: 999px;
        background: rgba(15, 23, 34, .92); backdrop-filter: blur(12px);
        color: #f3f7fa; font-size: 12.5px; font-weight: 500; letter-spacing: .01em;
        border: 1px solid rgba(103, 189, 208, .45);
        box-shadow: 0 10px 30px rgba(0, 0, 0, .38), 0 0 0 1px rgba(255,255,255,.06);
        pointer-events: auto; user-select: none; z-index: 5;
        transition: top .2s ease, bottom .2s ease, transform .2s ease;
      }
      .pill.show { display: inline-flex; }
      .pill.top { bottom: auto; top: 16px; }
      .dot {
        width: 8px; height: 8px; border-radius: 50%; background: #4bbce0;
        box-shadow: 0 0 0 0 rgba(75, 188, 224, .7); animation: pulse 1.6s infinite;
      }
      .dot.needs { background: #f59e0b; box-shadow: 0 0 0 0 rgba(245, 158, 11, .7); }
      @keyframes pulse {
        0% { box-shadow: 0 0 0 0 rgba(75, 188, 224, .65); }
        70% { box-shadow: 0 0 0 7px rgba(75, 188, 224, 0); }
        100% { box-shadow: 0 0 0 0 rgba(75, 188, 224, 0); }
      }
      .grp {
        font-size: 11px; padding: 2px 7px; border-radius: 999px;
        background: rgba(75, 188, 224, .16); color: #8adbf3; border: 1px solid rgba(75, 188, 224, .3);
      }
      .stop {
        border: 0; border-radius: 999px; padding: 4px 10px; cursor: pointer;
        background: rgba(239, 68, 68, .2); color: #fca5a5; font-size: 11.5px; font-weight: 600;
        transition: background .15s ease;
      }
      .stop:hover { background: rgba(239, 68, 68, .38); color: #fff; }
      .stop.ack { background: rgba(75, 188, 224, .28); color: #e0f7ff; }
      .ptr {
        position: fixed; left: 0; top: 0; width: 22px; height: 22px; display: none; pointer-events: none;
        z-index: 6; transform-origin: 4px 4px;
      }
      .ptr.show { display: block; }
      .ptr-chip {
        position: absolute; left: 18px; top: 16px; white-space: nowrap;
        padding: 3px 8px; border-radius: 6px; font-size: 11px; font-weight: 600;
        background: #0f1722; color: #8adbf3; border: 1px solid rgba(75, 188, 224, .45);
        box-shadow: 0 4px 12px rgba(0, 0, 0, .35);
      }
      .ripple {
        position: fixed; width: 14px; height: 14px; border-radius: 50%; pointer-events: none;
        border: 2px solid #4bbce0; opacity: 0; z-index: 5; transform: translate(-50%, -50%) scale(.4);
      }
      .ripple.pop { animation: rip .45s ease-out forwards; }
      @keyframes rip {
        from { opacity: .95; transform: translate(-50%, -50%) scale(.4); }
        to { opacity: 0; transform: translate(-50%, -50%) scale(2.8); }
      }
      /* Element Picker & Region Annotator */
      .pick-backdrop {
        position: fixed; inset: 0; background: rgba(8, 13, 20, .24); pointer-events: auto; cursor: crosshair; z-index: 20;
      }
      .pick-box {
        position: fixed; border: 2px solid #4bbce0; background: rgba(75, 188, 224, .14);
        pointer-events: none; box-shadow: 0 0 0 1px rgba(15, 23, 34, .65);
      }
      .pick-tip {
        position: fixed; padding: 5px 9px; border-radius: 6px; font-size: 11.5px; line-height: 1.35;
        background: rgba(15, 23, 34, .95); color: #e2eef5; border: 1px solid rgba(75, 188, 224, .5);
        pointer-events: none; max-width: 360px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
        box-shadow: 0 6px 18px rgba(0,0,0,.4); z-index: 22;
      }
      .toolbar {
        position: fixed; left: 50%; top: 14px; transform: translateX(-50%);
        display: inline-flex; align-items: center; gap: 8px; padding: 7px 12px; border-radius: 10px;
        background: rgba(15, 23, 34, .95); color: #eef6fb; font-size: 12px;
        border: 1px solid rgba(103, 189, 208, .45); box-shadow: 0 8px 28px rgba(0,0,0,.45); z-index: 30;
        pointer-events: auto;
      }
      .tb-btn {
        border: 1px solid rgba(255,255,255,.14); background: rgba(255,255,255,.06); color: #e5eef5;
        border-radius: 6px; padding: 4px 9px; font-size: 12px; cursor: pointer;
      }
      .tb-btn:hover { background: rgba(75, 188, 224, .22); border-color: rgba(75, 188, 224, .55); }
      .tb-btn.primary { background: linear-gradient(135deg, #4bbce0, #2e749c); border-color: transparent; color: #fff; font-weight: 600; }
      .tb-btn.active { background: rgba(75, 188, 224, .28); border-color: #4bbce0; color: #fff; }
      .tb-input {
        background: rgba(255,255,255,.08); border: 1px solid rgba(255,255,255,.18); color: #fff;
        border-radius: 6px; padding: 4px 8px; font-size: 12px; width: 170px; outline: none;
      }
      .draw-svg { position: fixed; inset: 0; pointer-events: none; z-index: 25; }
    `;
      frameEl = document.createElement("div");
      frameEl.className = "frame";
      barEl = document.createElement("div");
      barEl.className = "pill";
      const dot = document.createElement("span");
      dot.className = "dot";
      barTextEl = document.createElement("span");
      barTextEl.textContent = "Fufucode \u6B63\u5728\u64CD\u4F5C\u2026";
      groupBadgeEl = document.createElement("span");
      groupBadgeEl.className = "grp";
      groupBadgeEl.style.display = "none";
      stopBtnEl = document.createElement("button");
      stopBtnEl.type = "button";
      stopBtnEl.className = "stop";
      stopBtnEl.textContent = "\u505C\u6B62";
      stopBtnEl.addEventListener("click", (e) => {
        e.preventDefault();
        e.stopPropagation();
        if (stopBtnEl) {
          stopBtnEl.classList.add("ack");
          stopBtnEl.textContent = "\u5DF2\u53D1\u9001\u505C\u6B62\u2026";
        }
        chrome.runtime.sendMessage({ t: "overlay:stopRequested" }).catch(() => {
        });
      });
      barEl.append(dot, barTextEl, groupBadgeEl, stopBtnEl);
      barEl.addEventListener("mousemove", (e) => {
        if (!barEl) return;
        const r = barEl.getBoundingClientRect();
        if (e.clientY >= r.top - 12 && e.clientY <= r.bottom + 12) {
          barTop = !barTop;
          barEl.classList.toggle("top", barTop);
        }
      });
      pointerEl = document.createElement("div");
      pointerEl.className = "ptr";
      pointerEl.innerHTML = `<svg width="22" height="22" viewBox="0 0 24 24" fill="none"><path d="M4 3l7.2 17 2.5-6.2L20 11.2 4 3z" fill="#4BBCE0" stroke="#0F1722" stroke-width="1.8" stroke-linejoin="round"/></svg>`;
      pointerChipEl = document.createElement("span");
      pointerChipEl.className = "ptr-chip";
      pointerChipEl.style.display = "none";
      pointerEl.appendChild(pointerChipEl);
      rippleEl = document.createElement("div");
      rippleEl.className = "ripple";
      shadow.append(style, frameEl, barEl, pointerEl, rippleEl);
      (document.documentElement || document.body).appendChild(host);
      return shadow;
    }
    function setFavicon(active) {
      try {
        const head = document.head || document.documentElement;
        if (!head) return;
        if (active) {
          if (!origIcons) {
            origIcons = Array.from(document.querySelectorAll('link[rel*="icon"]')).map((el) => ({
              rel: el.getAttribute("rel") || "icon",
              href: el.getAttribute("href") || ""
            }));
          }
          document.querySelectorAll('link[rel*="icon"]').forEach((el) => el.remove());
          injectedIconEl = document.createElement("link");
          injectedIconEl.rel = "icon";
          injectedIconEl.type = "image/svg+xml";
          injectedIconEl.href = BRAND_ICON_SVG;
          head.appendChild(injectedIconEl);
        } else {
          if (injectedIconEl?.isConnected) injectedIconEl.remove();
          injectedIconEl = null;
          if (origIcons) {
            for (const item of origIcons) {
              const link = document.createElement("link");
              link.rel = item.rel;
              link.href = item.href;
              head.appendChild(link);
            }
            origIcons = null;
          }
        }
      } catch {
      }
    }
    function refreshBar() {
      ensureHost();
      if (!frameEl || !barEl || !barTextEl || !stopBtnEl) return;
      const dot = barEl.querySelector(".dot");
      frameEl.classList.toggle("on", working || needsYou);
      frameEl.classList.toggle("needs", needsYou);
      dot?.classList.toggle("needs", needsYou);
      barEl.classList.toggle("show", working || needsYou);
      stopBtnEl.classList.remove("ack");
      stopBtnEl.textContent = needsYou ? "\u67E5\u770B" : "\u505C\u6B62";
      setFavicon(working || needsYou);
    }
    function minimumJerk(t) {
      const t2 = t * t;
      const t3 = t2 * t;
      return t3 * (10 - 15 * t + 6 * t2);
    }
    function animatePointerTo(tx, ty, chip, onArrive) {
      ensureHost();
      if (!pointerEl || !pointerChipEl) return;
      if (animRaf) cancelAnimationFrame(animRaf);
      pointerEl.classList.add("show");
      if (chip) {
        pointerChipEl.textContent = chip;
        pointerChipEl.style.display = "inline-block";
      } else {
        pointerChipEl.style.display = "none";
      }
      const sx = curPointerX;
      const sy = curPointerY;
      const dist = Math.hypot(tx - sx, ty - sy);
      const dur = Math.min(480, Math.max(140, dist * 0.45));
      const start = performance.now();
      const step = (now) => {
        const elapsed = now - start;
        const p = Math.min(1, elapsed / dur);
        const ease = minimumJerk(p);
        curPointerX = sx + (tx - sx) * ease;
        curPointerY = sy + (ty - sy) * ease;
        const dx = tx - curPointerX;
        const lean = Math.max(-14, Math.min(14, dx * 0.04));
        if (pointerEl) {
          pointerEl.style.transform = `translate3d(${curPointerX}px, ${curPointerY}px, 0) rotate(${lean}deg)`;
        }
        if (barEl && (working || needsYou)) {
          const nearBottom = curPointerY > window.innerHeight - 90;
          const nearTop = curPointerY < 80;
          if (nearBottom && !barTop) {
            barTop = true;
            barEl.classList.add("top");
          } else if (nearTop && barTop) {
            barTop = false;
            barEl.classList.remove("top");
          }
        }
        if (p < 1) {
          animRaf = requestAnimationFrame(step);
        } else {
          animRaf = 0;
          onArrive?.();
        }
      };
      animRaf = requestAnimationFrame(step);
    }
    function triggerRipple(x, y) {
      if (!rippleEl) return;
      rippleEl.style.left = `${x}px`;
      rippleEl.style.top = `${y}px`;
      rippleEl.classList.remove("pop");
      void rippleEl.offsetWidth;
      rippleEl.classList.add("pop");
    }
    function buildElementMeta(el) {
      const htmlEl = el;
      const testId = el.getAttribute("data-testid") || el.getAttribute("data-test") || el.getAttribute("data-cy");
      const ariaLabel = el.getAttribute("aria-label");
      const role = el.getAttribute("role");
      const classes = Array.from(el.classList || []);
      let nthOfType = 1;
      let sib = el.previousElementSibling;
      while (sib) {
        if (sib.tagName === el.tagName) nthOfType++;
        sib = sib.previousElementSibling;
      }
      const desc = {
        tagName: el.tagName,
        id: htmlEl.id || void 0,
        testId,
        ariaLabel,
        nameAttr: el.getAttribute("name"),
        placeholder: el.getAttribute("placeholder"),
        classes,
        role,
        accessibleName: ariaLabel || (htmlEl.innerText || el.textContent || "").trim().slice(0, 50),
        nthOfType
      };
      const parts = [];
      let cur = el;
      for (let depth = 0; depth < 5 && cur && cur !== document.documentElement; depth++, cur = cur.parentElement) {
        let cNth = 1;
        let prev = cur.previousElementSibling;
        while (prev) {
          if (prev.tagName === cur.tagName) cNth++;
          prev = prev.previousElementSibling;
        }
        const seg = buildStableCssSegment({
          tagName: cur.tagName,
          id: cur.id || void 0,
          testId: cur.getAttribute("data-testid"),
          ariaLabel: cur.getAttribute("aria-label"),
          nameAttr: cur.getAttribute("name"),
          classes: Array.from(cur.classList || []),
          nthOfType: cNth
        });
        parts.unshift(seg);
        if (seg.startsWith("#") || seg.startsWith("[data-testid")) break;
      }
      const selector = parts.join(" > ");
      const playwrightSelector = buildPlaywrightLocatorFromDescriptor(desc, selector);
      return { selector, playwrightSelector };
    }
    function startElementPick() {
      const root = ensureHost();
      return new Promise((resolve) => {
        const box = document.createElement("div");
        box.className = "pick-box";
        const tip = document.createElement("div");
        tip.className = "pick-tip";
        tip.textContent = "\u79FB\u52A8\u5149\u6807\u9009\u62E9\u5143\u7D20\uFF0C\u70B9\u51FB\u62FE\u53D6\uFF0CEsc \u53D6\u6D88";
        root.append(box, tip);
        let lastEl = null;
        const cleanup = () => {
          window.removeEventListener("mousemove", onMove, true);
          window.removeEventListener("click", onClick, true);
          window.removeEventListener("keydown", onKey, true);
          box.remove();
          tip.remove();
        };
        const onMove = (e) => {
          const el = document.elementFromPoint(e.clientX, e.clientY);
          if (!el || el === host) return;
          lastEl = el;
          const r = el.getBoundingClientRect();
          box.style.left = `${r.left}px`;
          box.style.top = `${r.top}px`;
          box.style.width = `${r.width}px`;
          box.style.height = `${r.height}px`;
          const idPart = el.id ? `#${cssEscapeIdent(el.id)}` : "";
          const clsPart = el.classList?.length ? `.${Array.from(el.classList).slice(0, 2).join(".")}` : "";
          tip.textContent = `${el.tagName.toLowerCase()}${idPart}${clsPart} \xB7 ${Math.round(r.width)}\xD7${Math.round(r.height)}`;
          tip.style.left = `${Math.min(window.innerWidth - 370, Math.max(8, e.clientX + 14))}px`;
          tip.style.top = `${Math.max(8, r.top > 36 ? r.top - 30 : r.bottom + 8)}px`;
        };
        const onClick = (e) => {
          e.preventDefault();
          e.stopPropagation();
          e.stopImmediatePropagation();
          const target = lastEl || document.elementFromPoint(e.clientX, e.clientY);
          cleanup();
          if (!target) {
            resolve({ cancelled: true });
            return;
          }
          const r = target.getBoundingClientRect();
          const meta = buildElementMeta(target);
          resolve({
            rect: {
              x: Math.max(0, r.left),
              y: Math.max(0, r.top),
              width: Math.max(1, r.width),
              height: Math.max(1, r.height),
              dpr: window.devicePixelRatio || 1
            },
            point: { x: e.clientX, y: e.clientY },
            selector: meta.selector,
            playwrightSelector: meta.playwrightSelector
          });
        };
        const onKey = (e) => {
          if (e.key === "Escape") {
            e.preventDefault();
            cleanup();
            resolve({ cancelled: true });
          }
        };
        window.addEventListener("mousemove", onMove, true);
        window.addEventListener("click", onClick, true);
        window.addEventListener("keydown", onKey, true);
      });
    }
    function startRegionPick() {
      const root = ensureHost();
      return new Promise((resolve) => {
        const backdrop = document.createElement("div");
        backdrop.className = "pick-backdrop";
        const box = document.createElement("div");
        box.className = "pick-box";
        box.style.display = "none";
        const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
        svg.setAttribute("class", "draw-svg");
        svg.setAttribute("viewBox", `0 0 ${window.innerWidth} ${window.innerHeight}`);
        const toolbar = document.createElement("div");
        toolbar.className = "toolbar";
        let mode = "select";
        let activeColor = "#4BBCE0";
        let region = null;
        const strokes = [];
        const mkBtn = (label, extraClass = "") => {
          const b = document.createElement("button");
          b.type = "button";
          b.className = `tb-btn ${extraClass}`.trim();
          b.textContent = label;
          return b;
        };
        const selBtn = mkBtn("\u6846\u9009", "active");
        const penBtn = mkBtn("\u753B\u7B14");
        const rectBtn = mkBtn("\u77E9\u5F62");
        const colorBtn = mkBtn("\u84DD");
        colorBtn.style.color = activeColor;
        const noteInput = document.createElement("input");
        noteInput.className = "tb-input";
        noteInput.placeholder = "\u53EF\u9009\u6279\u6CE8\u8BF4\u660E\u2026";
        const fullBtn = mkBtn("\u5168\u89C6\u533A");
        const sendBtn = mkBtn("\u53D1\u9001", "primary");
        const cancelBtn = mkBtn("\u53D6\u6D88");
        const updateMode = (m) => {
          mode = m;
          selBtn.classList.toggle("active", m === "select");
          penBtn.classList.toggle("active", m === "pen");
          rectBtn.classList.toggle("active", m === "rect");
        };
        selBtn.onclick = () => updateMode("select");
        penBtn.onclick = () => updateMode("pen");
        rectBtn.onclick = () => updateMode("rect");
        colorBtn.onclick = () => {
          const palette = [
            ["#4BBCE0", "\u84DD"],
            ["#EF4444", "\u7EA2"],
            ["#F59E0B", "\u6A59"]
          ];
          const idx = palette.findIndex(([c]) => c === activeColor);
          const next = palette[(idx + 1) % palette.length];
          activeColor = next[0];
          colorBtn.textContent = next[1];
          colorBtn.style.color = activeColor;
        };
        const cleanup = () => {
          window.removeEventListener("keydown", onKey, true);
          backdrop.remove();
          box.remove();
          svg.remove();
          toolbar.remove();
        };
        fullBtn.onclick = () => {
          cleanup();
          resolve({
            fullViewport: true,
            rect: { x: 0, y: 0, width: window.innerWidth, height: window.innerHeight, dpr: window.devicePixelRatio || 1 },
            strokes,
            note: noteInput.value.trim() || void 0
          });
        };
        sendBtn.onclick = () => {
          const r = region ?? { x: 0, y: 0, width: window.innerWidth, height: window.innerHeight };
          cleanup();
          resolve({
            fullViewport: !region,
            rect: { ...r, dpr: window.devicePixelRatio || 1 },
            strokes,
            note: noteInput.value.trim() || void 0
          });
        };
        cancelBtn.onclick = () => {
          cleanup();
          resolve({ cancelled: true });
        };
        toolbar.append(selBtn, penBtn, rectBtn, colorBtn, noteInput, fullBtn, sendBtn, cancelBtn);
        root.append(backdrop, box, svg, toolbar);
        let dragging = false;
        let startX = 0;
        let startY = 0;
        let activeStroke = null;
        let activeSvgEl = null;
        backdrop.addEventListener("mousedown", (e) => {
          if (e.button !== 0) return;
          dragging = true;
          startX = e.clientX;
          startY = e.clientY;
          if (mode === "select") {
            box.style.display = "block";
            box.style.left = `${startX}px`;
            box.style.top = `${startY}px`;
            box.style.width = "0px";
            box.style.height = "0px";
          } else if (mode === "pen") {
            activeStroke = { kind: "pen", color: activeColor, points: [{ x: startX, y: startY }] };
            const poly = document.createElementNS("http://www.w3.org/2000/svg", "polyline");
            poly.setAttribute("fill", "none");
            poly.setAttribute("stroke", activeColor);
            poly.setAttribute("stroke-width", "3");
            poly.setAttribute("stroke-linecap", "round");
            poly.setAttribute("points", `${startX},${startY}`);
            svg.appendChild(poly);
            activeSvgEl = poly;
          } else {
            activeStroke = { kind: "rect", color: activeColor, points: [{ x: startX, y: startY }, { x: startX, y: startY }] };
            const rEl = document.createElementNS("http://www.w3.org/2000/svg", "rect");
            rEl.setAttribute("fill", "none");
            rEl.setAttribute("stroke", activeColor);
            rEl.setAttribute("stroke-width", "3");
            rEl.setAttribute("x", String(startX));
            rEl.setAttribute("y", String(startY));
            rEl.setAttribute("width", "0");
            rEl.setAttribute("height", "0");
            svg.appendChild(rEl);
            activeSvgEl = rEl;
          }
        });
        backdrop.addEventListener("mousemove", (e) => {
          if (!dragging) return;
          if (mode === "select") {
            const x = Math.min(startX, e.clientX);
            const y = Math.min(startY, e.clientY);
            const w = Math.abs(e.clientX - startX);
            const h = Math.abs(e.clientY - startY);
            box.style.left = `${x}px`;
            box.style.top = `${y}px`;
            box.style.width = `${w}px`;
            box.style.height = `${h}px`;
          } else if (mode === "pen" && activeStroke && activeSvgEl) {
            activeStroke.points.push({ x: e.clientX, y: e.clientY });
            activeSvgEl.setAttribute("points", activeStroke.points.map((p) => `${p.x},${p.y}`).join(" "));
          } else if (mode === "rect" && activeStroke && activeSvgEl) {
            activeStroke.points[1] = { x: e.clientX, y: e.clientY };
            activeSvgEl.setAttribute("x", String(Math.min(startX, e.clientX)));
            activeSvgEl.setAttribute("y", String(Math.min(startY, e.clientY)));
            activeSvgEl.setAttribute("width", String(Math.abs(e.clientX - startX)));
            activeSvgEl.setAttribute("height", String(Math.abs(e.clientY - startY)));
          }
        });
        backdrop.addEventListener("mouseup", (e) => {
          if (!dragging) return;
          dragging = false;
          if (mode === "select") {
            const x = Math.min(startX, e.clientX);
            const y = Math.min(startY, e.clientY);
            const w = Math.abs(e.clientX - startX);
            const h = Math.abs(e.clientY - startY);
            if (w >= 12 && h >= 12) {
              region = { x, y, width: w, height: h };
              updateMode("pen");
            }
          } else if (activeStroke) {
            strokes.push(activeStroke);
            activeStroke = null;
            activeSvgEl = null;
          }
        });
        const onKey = (e) => {
          if (e.key === "Escape") {
            e.preventDefault();
            cleanup();
            resolve({ cancelled: true });
          } else if (e.key === "Enter" && document.activeElement === noteInput) {
            e.preventDefault();
            sendBtn.click();
          }
        };
        window.addEventListener("keydown", onKey, true);
      });
    }
    const api = {
      showWorking(label = "Fufucode \u6B63\u5728\u64CD\u4F5C\u2026", groupLabel) {
        working = true;
        needsYou = false;
        ensureHost();
        if (barTextEl) barTextEl.textContent = label;
        if (groupBadgeEl) {
          groupBadgeEl.textContent = groupLabel || "";
          groupBadgeEl.style.display = groupLabel ? "inline-block" : "none";
        }
        refreshBar();
      },
      hideWorking() {
        working = false;
        if (pointerEl) pointerEl.classList.remove("show");
        refreshBar();
      },
      showNeedsYou(label = "\u9700\u8981\u4F60\u7684\u786E\u8BA4") {
        needsYou = true;
        ensureHost();
        if (barTextEl) barTextEl.textContent = label;
        refreshBar();
      },
      clearNeedsYou() {
        needsYou = false;
        refreshBar();
      },
      movePointer(x, y, actionLabel) {
        animatePointerTo(x, y, actionLabel);
      },
      clickPointer(x, y, actionLabel) {
        animatePointerTo(x, y, actionLabel, () => triggerRipple(x, y));
      },
      conceal() {
        if (host) {
          host.style.visibility = "hidden";
          host.style.opacity = "0";
        }
      },
      reveal() {
        if (host) {
          host.style.visibility = "visible";
          host.style.opacity = "1";
        }
      },
      startElementPick,
      startRegionPick
    };
    window.__fufucodeOverlay = api;
    chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
      if (!msg || typeof msg.t !== "string") return false;
      switch (msg.t) {
        case "overlay:ping":
          sendResponse({ ok: true });
          return false;
        case "overlay:showWorking":
          api.showWorking(msg.label, msg.groupLabel);
          sendResponse({ ok: true });
          return false;
        case "overlay:hideWorking":
          api.hideWorking();
          sendResponse({ ok: true });
          return false;
        case "overlay:needsYou":
          api.showNeedsYou(msg.label);
          sendResponse({ ok: true });
          return false;
        case "overlay:clearNeedsYou":
          api.clearNeedsYou();
          sendResponse({ ok: true });
          return false;
        case "overlay:pointerMove":
          api.movePointer(msg.x ?? 0, msg.y ?? 0, msg.label);
          sendResponse({ ok: true });
          return false;
        case "overlay:pointerClick":
          api.clickPointer(msg.x ?? 0, msg.y ?? 0, msg.label);
          sendResponse({ ok: true });
          return false;
        case "overlay:conceal":
          api.conceal();
          requestAnimationFrame(() => requestAnimationFrame(() => sendResponse({ ok: true })));
          return true;
        case "overlay:reveal":
          api.reveal();
          sendResponse({ ok: true });
          return false;
        case "overlay:pickElement":
          api.startElementPick().then((res) => sendResponse(res));
          return true;
        case "overlay:pickRegion":
          api.startRegionPick().then((res) => sendResponse(res));
          return true;
        default:
          return false;
      }
    });
  })();
})();
