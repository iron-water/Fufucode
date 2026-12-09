"use strict";
(() => {
  // src/shared/selectors.ts
  var cssEscapeIdent = (v) => v ? typeof CSS < "u" && CSS.escape ? CSS.escape(v) : v.replace(/([^a-zA-Z0-9_-])/g, "\\$1") : "", q = (v) => v.replace(/\\/g, "\\\\").replace(/"/g, '\\"');
  function buildPlaywrightLocatorFromDescriptor(d, fallbackCss) {
    let tag = d.tagName.toLowerCase();
    return d.testId ? `getByTestId("${q(d.testId)}")` : d.role && d.accessibleName ? `getByRole("${q(d.role)}", { name: "${q(d.accessibleName.slice(0, 64))}" })` : d.ariaLabel ? `getByLabel("${q(d.ariaLabel.slice(0, 64))}")` : d.placeholder && (tag === "input" || tag === "textarea") ? `getByPlaceholder("${q(d.placeholder.slice(0, 64))}")` : d.id && !/^\d|[.:[\]/\s]/.test(d.id) ? `locator("#${cssEscapeIdent(d.id)}")` : `locator("${q(fallbackCss)}")`;
  }
  function buildStableCssSegment(d) {
    let tag = d.tagName.toLowerCase();
    if (d.id && !/^\d|^(radix|headlessui|mui|ant|el-id)-?\d/.test(d.id)) return `#${cssEscapeIdent(d.id)}`;
    if (d.testId) return `[data-testid="${q(d.testId)}"]`;
    if (d.ariaLabel) return `${tag}[aria-label="${q(d.ariaLabel.slice(0, 60))}"]`;
    if (d.nameAttr && /^(input|select|textarea|button)$/.test(tag)) return `${tag}[name="${q(d.nameAttr)}"]`;
    let cls = (d.classes ?? []).filter((c) => c && c.length < 40 && !/^(css|sc|jsx|tw|_|svelte|chakra)-?[a-f0-9]{4,}$/i.test(c)).slice(0, 2);
    return `${tag}${cls.map((c) => `.${cssEscapeIdent(c)}`).join("")}${d.nthOfType && d.nthOfType > 1 ? `:nth-of-type(${d.nthOfType})` : ""}`;
  }

  // src/content/overlay.ts
  (() => {
    if (window.__fufucodeOverlay) return;
    let BRAND_SVG = "data:image/svg+xml," + encodeURIComponent(
      '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#67BDD0"/><stop offset="1" stop-color="#2E749C"/></linearGradient></defs><rect width="32" height="32" rx="8" fill="url(#g)"/><path d="M9 10l6 6-6 6M16 22h7" stroke="#fff" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round" fill="none"/></svg>'
    ), mk = (tag, cls, txt) => {
      let n = document.createElement(tag);
      return cls && (n.className = cls), txt !== void 0 && (n.textContent = txt), n;
    }, host = null, shadow = null, frameEl, barEl, barTxt, grpEl, stopBtn, ptrEl, ptrChip, rippleEl, working = !1, needsYou = !1, barTop = !1, curX = innerWidth / 2, curY = innerHeight / 2, origIcons = null, tempIcon = null;
    function ensureHost() {
      if (shadow && host?.isConnected) return shadow;
      host = document.createElement("fufucode-relay-overlay"), host.style.cssText = "position:fixed;inset:0;z-index:2147483646;pointer-events:none;", shadow = host.attachShadow({ mode: "closed" });
      let style = mk("style");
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
      svg.draw{position:fixed;inset:0;pointer-events:none;z-index:25}`, frameEl = mk("div", "frame"), barEl = mk("div", "pill");
      let dot = mk("span", "dot");
      return barTxt = mk("span", "", "Fufucode \u6B63\u5728\u64CD\u4F5C\u2026"), grpEl = mk("span", "grp"), stopBtn = mk("button", "stop", "\u505C\u6B62"), stopBtn.type = "button", stopBtn.onclick = (e) => {
        e.stopPropagation(), stopBtn.classList.add("ack"), needsYou ? (stopBtn.textContent = "\u5DF2\u6253\u5F00\u67E5\u770B\u2026", chrome.runtime.sendMessage({ t: "overlay:viewConfirmRequested" }).catch(() => {
        })) : (stopBtn.textContent = "\u5DF2\u53D1\u9001\u505C\u6B62\u2026", chrome.runtime.sendMessage({ t: "overlay:stopRequested" }).catch(() => {
        }));
      }, barEl.append(dot, barTxt, grpEl, stopBtn), barEl.addEventListener("mousemove", (e) => {
        let r = barEl.getBoundingClientRect();
        e.clientY >= r.top - 10 && e.clientY <= r.bottom + 10 && barEl.classList.toggle("top", barTop = !barTop);
      }), ptrEl = mk("div", "ptr"), ptrEl.innerHTML = '<svg width="22" height="22" viewBox="0 0 24 24" fill="none"><path d="M4 3l7.2 17 2.5-6.2L20 11.2 4 3z" fill="#4BBCE0" stroke="#0F1722" stroke-width="1.8"/></svg>', ptrChip = mk("span", "ptr-chip"), ptrChip.style.display = "none", ptrEl.appendChild(ptrChip), rippleEl = mk("div", "ripple"), shadow.append(style, frameEl, barEl, ptrEl, rippleEl), (document.documentElement || document.body).appendChild(host), shadow;
    }
    function setFavicon(on) {
      try {
        let head = document.head || document.documentElement;
        if (!head) return;
        on ? (origIcons ??= Array.from(document.querySelectorAll('link[rel*="icon"]')).map((l) => ({ rel: l.getAttribute("rel") || "icon", href: l.getAttribute("href") || "" })), document.querySelectorAll('link[rel*="icon"]').forEach((l) => l.remove()), tempIcon = Object.assign(document.createElement("link"), { rel: "icon", type: "image/svg+xml", href: BRAND_SVG }), head.appendChild(tempIcon)) : (tempIcon?.remove(), tempIcon = null, origIcons?.forEach((i) => head.appendChild(Object.assign(document.createElement("link"), i))), origIcons = null);
      } catch {
      }
    }
    function refresh() {
      ensureHost();
      let active = working || needsYou;
      frameEl.className = `frame${active ? " on" : ""}${needsYou ? " needs" : ""}`, barEl.querySelector(".dot")?.classList.toggle("needs", needsYou), barEl.classList.toggle("show", active), stopBtn.classList.remove("ack"), stopBtn.textContent = needsYou ? "\u67E5\u770B" : "\u505C\u6B62", setFavicon(active);
    }
    function movePointer(tx, ty, chip, click = !1) {
      ensureHost(), ptrEl.classList.add("show"), ptrChip.textContent = chip || "", ptrChip.style.display = chip ? "inline-block" : "none";
      let lean = Math.max(-14, Math.min(14, (tx - curX) * 0.04)), dur = Math.min(460, Math.max(140, Math.hypot(tx - curX, ty - curY) * 0.45)), anim = ptrEl.animate(
        [
          { transform: `translate3d(${curX}px,${curY}px,0) rotate(${lean}deg)` },
          { transform: `translate3d(${tx}px,${ty}px,0) rotate(0deg)` }
        ],
        { duration: dur, easing: "cubic-bezier(0.45,0.05,0.55,0.95)", fill: "forwards" }
      );
      curX = tx, curY = ty, (ty > innerHeight - 90 && !barTop || ty < 80 && barTop) && barEl.classList.toggle("top", barTop = !barTop), click && anim.finished.then(() => {
        rippleEl.style.left = `${tx}px`, rippleEl.style.top = `${ty}px`, rippleEl.animate(
          [{ opacity: 0.95, transform: "translate(-50%,-50%) scale(.4)" }, { opacity: 0, transform: "translate(-50%,-50%) scale(2.8)" }],
          { duration: 420, easing: "ease-out" }
        );
      }).catch(() => {
      });
    }
    function elementSelectorMeta(el) {
      let parts = [];
      for (let cur = el, d = 0; d < 5 && cur && cur !== document.documentElement; d++, cur = cur.parentElement) {
        let nth = 1;
        for (let p = cur.previousElementSibling; p; p = p.previousElementSibling) p.tagName === cur.tagName && nth++;
        let seg = buildStableCssSegment({
          tagName: cur.tagName,
          id: cur.id || void 0,
          testId: cur.getAttribute("data-testid"),
          ariaLabel: cur.getAttribute("aria-label"),
          nameAttr: cur.getAttribute("name"),
          classes: [...cur.classList],
          nthOfType: nth
        });
        if (parts.unshift(seg), seg.startsWith("#") || seg.startsWith("[data-testid")) break;
      }
      let selector = parts.join(" > ");
      return {
        selector,
        playwrightSelector: buildPlaywrightLocatorFromDescriptor({
          tagName: el.tagName,
          id: el.id || void 0,
          testId: el.getAttribute("data-testid"),
          ariaLabel: el.getAttribute("aria-label"),
          nameAttr: el.getAttribute("name"),
          placeholder: el.getAttribute("placeholder"),
          role: el.getAttribute("role"),
          accessibleName: el.getAttribute("aria-label") || (el.textContent || "").trim().slice(0, 50)
        }, selector)
      };
    }
    function deepPick(x, y) {
      let doc = document, lx = x, ly = y, dx = 0, dy = 0;
      for (let d = 0; d < 8; d++) {
        let hit = doc.elementFromPoint(lx, ly);
        if (!hit || hit === host) return null;
        if (hit.shadowRoot) {
          let inner = hit.shadowRoot.elementFromPoint(lx, ly);
          if (inner && inner !== hit) {
            doc = hit.shadowRoot;
            continue;
          }
        }
        if (hit.tagName === "IFRAME")
          try {
            let idoc = hit.contentDocument;
            if (idoc) {
              let ir = hit.getBoundingClientRect();
              dx += ir.left, dy += ir.top, lx -= ir.left, ly -= ir.top, doc = idoc;
              continue;
            }
          } catch {
          }
        let r = hit.getBoundingClientRect();
        return { el: hit, left: r.left + dx, top: r.top + dy, width: r.width, height: r.height };
      }
      return null;
    }
    function startElementPick() {
      let root = ensureHost();
      return new Promise((resolve) => {
        let box = mk("div", "box"), tip = mk("div", "tip", "\u60AC\u505C\u9009\u5143\u7D20\uFF0C\u70B9\u51FB\u62FE\u53D6\uFF0CEsc \u53D6\u6D88");
        root.append(box, tip);
        let last = null, done = (v) => {
          removeEventListener("mousemove", onMove, !0), removeEventListener("click", onClick, !0), removeEventListener("keydown", onKey, !0), box.remove(), tip.remove(), resolve(v);
        }, onMove = (e) => {
          let hit = deepPick(e.clientX, e.clientY);
          hit && (last = hit, Object.assign(box.style, { left: `${hit.left}px`, top: `${hit.top}px`, width: `${hit.width}px`, height: `${hit.height}px` }), tip.textContent = `${hit.el.tagName.toLowerCase()}${hit.el.id ? "#" + cssEscapeIdent(hit.el.id) : ""} \xB7 ${Math.round(hit.width)}\xD7${Math.round(hit.height)}`, tip.style.left = `${Math.min(innerWidth - 320, Math.max(8, e.clientX + 12))}px`, tip.style.top = `${Math.max(8, hit.top > 36 ? hit.top - 30 : hit.top + hit.height + 8)}px`);
        }, onClick = (e) => {
          e.preventDefault(), e.stopPropagation();
          let hit = last || deepPick(e.clientX, e.clientY);
          if (!hit) return done({ cancelled: !0 });
          done({
            rect: { x: Math.max(0, hit.left), y: Math.max(0, hit.top), width: Math.max(1, hit.width), height: Math.max(1, hit.height), dpr: devicePixelRatio || 1, vw: innerWidth, vh: innerHeight },
            point: { x: e.clientX, y: e.clientY },
            ...elementSelectorMeta(hit.el)
          });
        }, onKey = (e) => {
          e.key === "Escape" && (e.preventDefault(), done({ cancelled: !0 }));
        };
        addEventListener("mousemove", onMove, !0), addEventListener("click", onClick, !0), addEventListener("keydown", onKey, !0);
      });
    }
    function startRegionPick() {
      let root = ensureHost();
      return new Promise((resolve) => {
        let bg = mk("div", "bg"), box = mk("div", "box"), tb = mk("div", "tb"), note = mk("input", "in");
        box.style.display = "none", note.placeholder = "\u53EF\u9009\u8BF4\u660E\u2026";
        let svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
        svg.setAttribute("class", "draw"), svg.setAttribute("viewBox", `0 0 ${innerWidth} ${innerHeight}`);
        let mode = "select", color = "#4BBCE0", region = null, strokes = [], strokeEls = [], bSel = mk("button", "b on", "\u6846\u9009"), bPen = mk("button", "b", "\u753B\u7B14"), bRect = mk("button", "b", "\u77E9\u5F62"), bTxt = mk("button", "b", "\u6587\u5B57"), bCol = mk("button", "b", "\u84DD"), bUndo = mk("button", "b", "\u64A4\u9500"), bClr = mk("button", "b", "\u6E05\u7A7A"), bFull = mk("button", "b", "\u5168\u89C6\u533A"), bSend = mk("button", "b pri", "\u53D1\u9001"), bCan = mk("button", "b", "\u53D6\u6D88");
        bCol.style.color = color;
        let setMode = (m) => {
          mode = m, bSel.classList.toggle("on", m === "select"), bPen.classList.toggle("on", m === "pen"), bRect.classList.toggle("on", m === "rect"), bTxt.classList.toggle("on", m === "text");
        };
        bSel.onclick = () => setMode("select"), bPen.onclick = () => setMode("pen"), bRect.onclick = () => setMode("rect"), bTxt.onclick = () => setMode("text"), bCol.onclick = () => {
          let p = [["#4BBCE0", "\u84DD"], ["#EF4444", "\u7EA2"], ["#F59E0B", "\u6A59"]], n = p[(p.findIndex(([c]) => c === color) + 1) % 3];
          color = n[0], bCol.textContent = n[1], bCol.style.color = color;
        }, bUndo.onclick = () => {
          strokes.pop(), strokeEls.pop()?.remove();
        }, bClr.onclick = () => {
          for (strokes.length = 0; strokeEls.length; ) strokeEls.pop()?.remove();
          region = null, box.style.display = "none", setMode("select");
        };
        let txtBox = null, done = (v) => {
          removeEventListener("mousemove", onWinMove, !0), removeEventListener("mouseup", onWinUp, !0), removeEventListener("keydown", onKey, !0), txtBox?.remove(), bg.remove(), box.remove(), svg.remove(), tb.remove(), resolve(v);
        };
        bFull.onclick = () => done({ fullViewport: !0, rect: { x: 0, y: 0, width: innerWidth, height: innerHeight, dpr: devicePixelRatio || 1, vw: innerWidth, vh: innerHeight }, strokes, note: note.value.trim() || void 0 }), bSend.onclick = () => done({ fullViewport: !region, rect: { ...region ?? { x: 0, y: 0, width: innerWidth, height: innerHeight }, dpr: devicePixelRatio || 1, vw: innerWidth, vh: innerHeight }, strokes, note: note.value.trim() || void 0 }), bCan.onclick = () => done({ cancelled: !0 }), tb.append(bSel, bPen, bRect, bTxt, bCol, bUndo, bClr, note, bFull, bSend, bCan), root.append(bg, box, svg, tb);
        let drag = !1, sx = 0, sy = 0, curS = null, curEl = null;
        bg.onmousedown = (e) => {
          if (e.button === 0) {
            if (mode === "text") {
              txtBox?.remove();
              let tx = e.clientX, ty = e.clientY, inp = mk("input", "in");
              inp.placeholder = "\u8F93\u5165\u6587\u5B57\u6807\u6CE8\u540E\u56DE\u8F66\u2026", Object.assign(inp.style, { position: "fixed", left: `${Math.min(innerWidth - 180, tx)}px`, top: `${Math.max(54, ty - 14)}px`, zIndex: "35", width: "170px", background: "#0f1722f5", borderColor: color });
              let commit = () => {
                let t = inp.value.trim();
                if (inp.remove(), txtBox = null, !t) return;
                let label = document.createElementNS("http://www.w3.org/2000/svg", "text");
                label.setAttribute("x", String(tx)), label.setAttribute("y", String(ty)), label.setAttribute("fill", color), label.setAttribute("font-size", "14"), label.setAttribute("font-weight", "600"), label.setAttribute("paint-order", "stroke"), label.setAttribute("stroke", "#0f1722"), label.setAttribute("stroke-width", "3"), label.textContent = t, svg.appendChild(label), strokes.push({ kind: "text", color, points: [{ x: tx, y: ty }], text: t }), strokeEls.push(label);
              };
              inp.onkeydown = (ke) => {
                ke.key === "Enter" ? (ke.preventDefault(), ke.stopPropagation(), commit()) : ke.key === "Escape" && (ke.preventDefault(), ke.stopPropagation(), inp.remove(), txtBox = null);
              }, inp.onblur = commit, root.appendChild(inp), txtBox = inp, setTimeout(() => inp.focus(), 0);
              return;
            }
            drag = !0, sx = e.clientX, sy = e.clientY, mode === "select" ? Object.assign(box.style, { display: "block", left: `${sx}px`, top: `${sy}px`, width: "0", height: "0" }) : (curS = { kind: mode, color, points: [{ x: sx, y: sy }, ...mode === "rect" ? [{ x: sx, y: sy }] : []] }, curEl = document.createElementNS("http://www.w3.org/2000/svg", mode === "pen" ? "polyline" : "rect"), curEl.setAttribute("fill", "none"), curEl.setAttribute("stroke", color), curEl.setAttribute("stroke-width", "3"), svg.appendChild(curEl));
          }
        };
        let onWinMove = (e) => {
          if (!drag) return;
          let x = Math.min(sx, e.clientX), y = Math.min(sy, e.clientY), w = Math.abs(e.clientX - sx), h = Math.abs(e.clientY - sy);
          mode === "select" ? Object.assign(box.style, { left: `${x}px`, top: `${y}px`, width: `${w}px`, height: `${h}px` }) : mode === "pen" && curS && curEl ? (curS.points.push({ x: e.clientX, y: e.clientY }), curEl.setAttribute("points", curS.points.map((p) => `${p.x},${p.y}`).join(" "))) : curS && curEl && (curS.points[1] = { x: e.clientX, y: e.clientY }, curEl.setAttribute("x", String(x)), curEl.setAttribute("y", String(y)), curEl.setAttribute("width", String(w)), curEl.setAttribute("height", String(h)));
        }, onWinUp = (e) => {
          if (drag)
            if (drag = !1, mode === "select") {
              let w = Math.abs(e.clientX - sx), h = Math.abs(e.clientY - sy);
              w >= 12 && h >= 12 ? (region = { x: Math.min(sx, e.clientX), y: Math.min(sy, e.clientY), width: w, height: h }, setMode("pen")) : (region = null, box.style.display = "none");
            } else curS && curEl && (strokes.push(curS), strokeEls.push(curEl), curS = null, curEl = null);
        }, onKey = (e) => {
          e.key === "Escape" ? (e.preventDefault(), done({ cancelled: !0 })) : (e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "z" ? (e.preventDefault(), bUndo.click()) : e.key === "Enter" && document.activeElement === note && bSend.click();
        };
        addEventListener("mousemove", onWinMove, !0), addEventListener("mouseup", onWinUp, !0), addEventListener("keydown", onKey, !0);
      });
    }
    let api = {
      showWorking(label = "Fufucode \u6B63\u5728\u64CD\u4F5C\u2026", g) {
        working = !0, needsYou = !1, ensureHost(), barTxt.textContent = label, grpEl.textContent = g || "", grpEl.style.display = g ? "inline-block" : "none", refresh();
      },
      hideWorking() {
        working = !1, ptrEl.classList.remove("show"), refresh();
      },
      showNeedsYou(label = "\u9700\u8981\u4F60\u7684\u786E\u8BA4") {
        needsYou = !0, ensureHost(), barTxt.textContent = label, refresh();
      },
      clearNeedsYou() {
        needsYou = !1, refresh();
      },
      movePointer: (x, y, l) => movePointer(x, y, l, !1),
      clickPointer: (x, y, l) => movePointer(x, y, l, !0),
      conceal() {
        host && Object.assign(host.style, { visibility: "hidden", opacity: "0" });
      },
      reveal() {
        host && Object.assign(host.style, { visibility: "visible", opacity: "1" });
      },
      startElementPick,
      startRegionPick
    };
    window.__fufucodeOverlay = api, chrome.runtime.onMessage.addListener((m, _s, reply) => {
      let t = m?.t;
      if (typeof t != "string" || !t.startsWith("overlay:")) return !1;
      let act = t.slice(8);
      if (act === "ping")
        return reply({ ok: !0 }), !1;
      if (act === "conceal")
        return api.conceal(), requestAnimationFrame(() => requestAnimationFrame(() => reply({ ok: !0 }))), !0;
      if (act === "pickElement")
        return api.startElementPick().then(reply), !0;
      if (act === "pickRegion")
        return api.startRegionPick().then(reply), !0;
      let syncMap = {
        showWorking: () => api.showWorking(m.label, m.groupLabel),
        hideWorking: () => api.hideWorking(),
        needsYou: () => api.showNeedsYou(m.label),
        clearNeedsYou: () => api.clearNeedsYou(),
        pointerMove: () => api.movePointer(m.x ?? 0, m.y ?? 0, m.label),
        pointerClick: () => api.clickPointer(m.x ?? 0, m.y ?? 0, m.label),
        reveal: () => api.reveal()
      };
      return syncMap[act] && (syncMap[act](), reply({ ok: !0 })), !1;
    });
  })();
})();
