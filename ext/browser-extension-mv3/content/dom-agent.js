"use strict";
(() => {
  // src/shared/redaction.ts
  var SECRET_QUERY = /* @__PURE__ */ new Set([
    "token",
    "access_token",
    "id_token",
    "refresh_token",
    "api_key",
    "apikey",
    "key",
    "secret",
    "password",
    "passwd",
    "code",
    "auth",
    "signature",
    "x-amz-signature",
    "x-amz-security-token"
  ]);
  function redactText(s) {
    return s && s.replace(/\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*/gi, "$1 [REDACTED]").replace(/\b(sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{24,}|AKIA[0-9A-Z]{16})\b/g, "[REDACTED_TOKEN]").replace(/("(?:password|passwd|secret|token|apiKey|api_key|accessToken|access_token|refreshToken|authorization|cookie)"\s*:\s*")([^"]*)(")/gi, "$1[REDACTED]$3").replace(/(https?:\/\/)([^/\s:@]+):([^/\s@]+)@/gi, "$1[REDACTED]:[REDACTED]@");
  }
  function redactUrl(rawUrl) {
    if (!rawUrl) return rawUrl;
    try {
      let u = new URL(rawUrl);
      (u.username || u.password) && (u.username = u.username ? "[REDACTED]" : "", u.password = u.password ? "[REDACTED]" : "");
      for (let k of Array.from(u.searchParams.keys()))
        SECRET_QUERY.has(k.toLowerCase()) && u.searchParams.set(k, "[REDACTED]");
      return redactText(u.toString());
    } catch {
      return redactText(rawUrl);
    }
  }

  // src/content/dom-agent.ts
  (() => {
    if (window.__fufucodeDomAgent) return;
    let refs = /* @__PURE__ */ new Map(), ariaRefs = /* @__PURE__ */ new Map(), Q = 'a[href],button,input,select,textarea,[role="button"],[role="link"],[role="menuitem"],[role="tab"],[contenteditable="true"]';
    function collectRoots(root, out = []) {
      out.push(root);
      let els = root.querySelectorAll?.("*") ?? [];
      for (let i = 0; i < els.length && out.length < 64; i++) {
        let el = els[i];
        if (el.tagName !== "FUFUCODE-RELAY-OVERLAY" && (el.shadowRoot && collectRoots(el.shadowRoot, out), el.tagName === "IFRAME"))
          try {
            let doc = el.contentDocument;
            doc && collectRoots(doc, out);
          } catch {
          }
      }
      return out;
    }
    function deepQuerySelectorAll(selector) {
      let out = [];
      for (let r of collectRoots(document))
        try {
          out.push(...Array.from(r.querySelectorAll(selector)));
        } catch {
        }
      return out;
    }
    function deepQuerySelector(selector) {
      for (let r of collectRoots(document))
        try {
          let hit = r.querySelector(selector);
          if (hit) return hit;
        } catch {
        }
      return null;
    }
    function queryByXPath(expr) {
      if (typeof document.evaluate != "function") return null;
      try {
        let res = document.evaluate(expr, document, null, 9, null);
        return res.singleNodeValue instanceof Element ? res.singleNodeValue : null;
      } catch {
        return null;
      }
    }
    function normalizeText(raw) {
      return (raw || "").replace(/\s+/g, " ").trim();
    }
    function isElementVisible(el) {
      let r = el.getBoundingClientRect();
      if (r.width <= 0 || r.height <= 0) return !1;
      let cs = getComputedStyle(el);
      return cs.display !== "none" && cs.visibility !== "hidden";
    }
    function queryByText(rawNeedle) {
      let trimmed = rawNeedle.trim(), quoted = /^["'](.*)["']$/.exec(trimmed), exact = quoted !== null, needle = (quoted ? quoted[1] : trimmed).toLowerCase();
      if (!needle) return null;
      let fallback = null;
      for (let el of deepQuerySelectorAll("button,a,input,select,textarea,[role],label,summary,h1,h2,h3,h4,p,span,div,li,td,th")) {
        let txt = normalizeText(
          el.getAttribute("aria-label") || el.innerText || el.textContent || el.value
        ).toLowerCase();
        if (!(!txt || !(exact ? txt === needle : txt.includes(needle)))) {
          if (isElementVisible(el)) return el;
          fallback ??= el;
        }
      }
      return fallback;
    }
    function queryByAria(spec) {
      let roleMatch = /^([a-z]+)\[name=["'](.+)["']\]$/i.exec(spec.trim()), wantRole = roleMatch?.[1]?.toLowerCase(), needle = (roleMatch ? roleMatch[2] : spec.trim()).toLowerCase();
      for (let el of deepQuerySelectorAll("*")) {
        let role = inferRole(el);
        if (wantRole && role !== wantRole) continue;
        let name = accessibleNameOf(el).toLowerCase();
        if (name && (name === needle || name.includes(needle))) return el;
      }
      return null;
    }
    function queryUnifiedSelector(selector) {
      let trimmed = selector.trim(), ariaRef = /^(?:(?:aria-ref=|aria-ref\/|ariaref\/)\s*|@?)(e\d+)$/i.exec(trimmed);
      return ariaRef ? ariaRefs.get(ariaRef[1].toLowerCase()) ?? null : /^\d+$/.test(trimmed) ? refs.get(Number(trimmed)) ?? null : trimmed.startsWith("xpath/") ? queryByXPath(trimmed.slice(6)) : trimmed.startsWith("text/") ? queryByText(trimmed.slice(5)) : trimmed.startsWith("aria/") ? queryByAria(trimmed.slice(5)) : trimmed.startsWith("pierce/") ? deepQuerySelector(trimmed.slice(7)) : deepQuerySelector(trimmed);
    }
    function deepElementFromPoint(x, y) {
      let doc = document, curX = x, curY = y;
      for (let d = 0; d < 8; d++) {
        let el = doc.elementFromPoint(curX, curY);
        if (!el || el.tagName === "FUFUCODE-RELAY-OVERLAY") return null;
        if (el.shadowRoot) {
          let inner = el.shadowRoot.elementFromPoint(curX, curY);
          if (inner && inner !== el) {
            doc = el.shadowRoot, el = inner;
            continue;
          }
        }
        if (el.tagName === "IFRAME")
          try {
            let idoc = el.contentDocument;
            if (idoc) {
              let ir = el.getBoundingClientRect();
              curX -= ir.left, curY -= ir.top, doc = idoc;
              continue;
            }
          } catch {
          }
        return el;
      }
      return null;
    }
    function accessibleNameOf(el) {
      let inp = el;
      return redactText(normalizeText(
        el.getAttribute("aria-label") || el.getAttribute("alt") || el.getAttribute("title") || el.getAttribute("placeholder") || (el.tagName === "INPUT" && /submit|button|reset/i.test(inp.type) ? inp.value : "") || el.innerText || el.textContent
      ).slice(0, 120));
    }
    function inferRole(el) {
      let explicit = el.getAttribute("role");
      if (explicit) return explicit.toLowerCase();
      let tag = el.tagName;
      if (tag === "A" && el.hasAttribute("href")) return "link";
      if (tag === "BUTTON" || tag === "SUMMARY") return "button";
      if (tag === "SELECT") return "combobox";
      if (tag === "TEXTAREA") return "textbox";
      if (tag === "IMG") return "img";
      if (tag === "NAV") return "navigation";
      if (tag === "MAIN") return "main";
      if (tag === "HEADER") return "banner";
      if (tag === "FOOTER") return "contentinfo";
      if (tag === "FORM") return "form";
      if (tag === "DIALOG") return "dialog";
      if (/^H[1-6]$/.test(tag)) return "heading";
      if (tag === "UL" || tag === "OL") return "list";
      if (tag === "LI") return "listitem";
      if (tag === "TABLE") return "table";
      if (tag === "TR") return "row";
      if (tag === "INPUT") {
        let t = (el.type || "text").toLowerCase();
        return t === "checkbox" ? "checkbox" : t === "radio" ? "radio" : t === "submit" || t === "button" || t === "reset" || t === "image" ? "button" : t === "range" ? "slider" : t === "search" ? "searchbox" : "textbox";
      }
      return el.isContentEditable ? "textbox" : null;
    }
    function describeElement(el) {
      let inp = el, text = redactText((el.getAttribute("aria-label") || el.innerText || el.textContent || inp.value || "").trim().replace(/\s+/g, " ").slice(0, 100)), type = (el.tagName === "INPUT" || el.tagName === "BUTTON") && inp.type || void 0;
      return {
        tagName: el.tagName.toLowerCase(),
        type,
        role: inferRole(el),
        text,
        selector: el.id ? `#${CSS.escape(el.id)}` : void 0,
        isSubmitLike: el.tagName === "BUTTON" && (inp.type === "submit" || !!el.closest("form")) || el.tagName === "INPUT" && inp.type === "submit"
      };
    }
    function collectState() {
      refs.clear();
      let elements = [];
      for (let el of deepQuerySelectorAll(Q)) {
        if (elements.length >= 140) break;
        let r = el.getBoundingClientRect(), cs = getComputedStyle(el);
        if (r.width <= 1 || r.height <= 1 || r.bottom < -120 || r.top > innerHeight + 120 || cs.visibility === "hidden" || cs.display === "none") continue;
        let ref = elements.length + 1;
        refs.set(ref, el);
        let inp = el, desc = describeElement(el);
        elements.push({
          ref,
          ariaRef: `e${ref}`,
          tag: desc.tagName,
          type: desc.type,
          role: desc.role,
          placeholder: el.getAttribute("placeholder") || void 0,
          name: el.getAttribute("name") || void 0,
          selector: desc.selector,
          text: desc.text,
          rect: { x: Math.round(r.left), y: Math.round(r.top), width: Math.round(r.width), height: Math.round(r.height) },
          isSubmitLike: desc.isSubmitLike,
          value: el.tagName === "SELECT" || el.tagName === "TEXTAREA" || el.tagName === "INPUT" && !/password|hidden/i.test(inp.type) ? redactText(String(inp.value ?? "").slice(0, 100)) : void 0
        });
      }
      return {
        url: redactUrl(location.href),
        title: document.title,
        viewport: { width: innerWidth, height: innerHeight, scrollX, scrollY },
        interactiveCount: elements.length,
        elements,
        textPreview: redactText((document.body?.innerText || "").slice(0, 4e3))
      };
    }
    function ariaSnapshot(a = {}) {
      ariaRefs.clear();
      let rootSel = typeof a.selector == "string" && a.selector ? a.selector : null, root = (rootSel ? queryUnifiedSelector(rootSel) : null) || document.body || document.documentElement;
      if (rootSel && !root) throw new Error(`aria_snapshot: \u672A\u627E\u5230\u6839\u9009\u62E9\u5668 ${rootSel}`);
      let maxDepth = Math.min(18, Math.max(2, Number(a.maxDepth ?? a.depth) || 12)), lines = [], hrefs = {}, idx = 0, interactiveRoles = /* @__PURE__ */ new Set(["button", "link", "textbox", "searchbox", "checkbox", "radio", "combobox", "slider", "menuitem", "tab", "switch"]), structuralRoles = /* @__PURE__ */ new Set(["navigation", "main", "banner", "contentinfo", "form", "dialog", "heading", "list", "listitem", "table", "row", "region", "img"]), walk = (el, depth) => {
        if (depth > maxDepth || lines.length >= 260 || el.tagName === "FUFUCODE-RELAY-OVERLAY" || el.tagName === "SCRIPT" || el.tagName === "STYLE" || el.tagName === "NOSCRIPT" || !isElementVisible(el)) return;
        let role = inferRole(el), keep = role !== null && (interactiveRoles.has(role) || structuralRoles.has(role)), nextDepth = depth;
        if (keep && role) {
          let refId = `e${++idx}`;
          ariaRefs.set(refId, el);
          let name = accessibleNameOf(el).slice(0, 90), inp = el, attrs = [`ref=${refId}`];
          role === "heading" && /^H([1-6])$/.test(el.tagName) && attrs.push(`level=${el.tagName[1]}`), (inp.disabled || el.getAttribute("aria-disabled") === "true") && attrs.push("disabled"), typeof inp.checked == "boolean" && (role === "checkbox" || role === "radio") && attrs.push(inp.checked ? "checked" : "unchecked");
          let expanded = el.getAttribute("aria-expanded");
          (expanded === "true" || expanded === "false") && attrs.push(`expanded=${expanded}`), el.tagName === "A" && el.href && (hrefs[refId] = redactUrl(el.href));
          let val = el.tagName === "INPUT" && !/password|hidden|submit|button|checkbox|radio/i.test(inp.type) || el.tagName === "TEXTAREA" || el.tagName === "SELECT" ? redactText(String(inp.value ?? "").slice(0, 80)) : "", valPart = val ? `: ${JSON.stringify(val)}` : "", namePart = name ? ` ${JSON.stringify(name)}` : "";
          lines.push(`${"  ".repeat(depth)}- ${role}${namePart} [${attrs.join(", ")}]${valPart}`), nextDepth = depth + 1;
        }
        if (el.shadowRoot)
          for (let ch of Array.from(el.shadowRoot.children)) walk(ch, nextDepth);
        if (el.tagName === "IFRAME")
          try {
            let doc = el.contentDocument;
            doc?.body && walk(doc.body, nextDepth);
          } catch {
          }
        for (let ch of Array.from(el.children)) walk(ch, nextDepth);
      };
      return root && walk(root, 0), {
        url: redactUrl(location.href),
        title: document.title,
        viewport: { width: innerWidth, height: innerHeight, scrollX, scrollY },
        snapshot: lines.join(`
`),
        hrefs,
        refCount: idx
      };
    }
    let centerOf = (el) => {
      let r = el.getBoundingClientRect(), dx = 0, dy = 0, win = el.ownerDocument.defaultView;
      for (; win && win !== window && win.frameElement; ) {
        let fr = win.frameElement.getBoundingClientRect();
        dx += fr.left, dy += fr.top, win = win.parent;
      }
      return { x: dx + r.left + r.width / 2, y: dy + r.top + r.height / 2, width: r.width, height: r.height };
    }, resolve = (a) => typeof a.ref == "number" ? refs.get(a.ref) ?? ariaRefs.get(`e${a.ref}`) ?? null : typeof a.ref == "string" ? queryUnifiedSelector(a.ref) : typeof a.selector == "string" && a.selector ? queryUnifiedSelector(a.selector) : typeof a.x == "number" && typeof a.y == "number" ? deepElementFromPoint(a.x, a.y) : null;
    function peekTarget(a) {
      let el = resolve(a);
      return el ? { found: !0, ...describeElement(el) } : { found: !1 };
    }
    function prepareTarget(a) {
      let el = resolve(a);
      if (!el) return { found: !1 };
      el.scrollIntoView?.({ block: "center", inline: "center", behavior: "instant" });
      let pt = centerOf(el), desc = describeElement(el), inp = el;
      if (a.focus === !0) {
        if (el.focus?.(), a.selectAll === !0)
          if (el.isContentEditable) {
            let range = document.createRange();
            range.selectNodeContents(el);
            let sel = getSelection();
            sel?.removeAllRanges(), sel?.addRange(range);
          } else typeof inp.select == "function" && inp.select();
        else if (a.collapseEnd === !0)
          if (el.isContentEditable) {
            let range = document.createRange();
            range.selectNodeContents(el), range.collapse(!1);
            let sel = getSelection();
            sel?.removeAllRanges(), sel?.addRange(range);
          } else
            try {
              inp.setSelectionRange(inp.value.length, inp.value.length);
            } catch {
            }
      }
      return {
        found: !0,
        ...desc,
        x: pt.x,
        y: pt.y,
        width: pt.width,
        height: pt.height,
        disabled: !!inp.disabled,
        readOnly: !!inp.readOnly,
        isContentEditable: !!el.isContentEditable,
        valueLength: el.isContentEditable ? el.textContent?.length ?? 0 : String(inp.value ?? "").length
      };
    }
    async function waitCondition(a) {
      let timeoutMs = Math.min(3e4, Math.max(100, Number(a.timeoutMs ?? a.ms) || 5e3)), started = Date.now(), deadline = started + timeoutMs, wantText = typeof a.text == "string" && a.text.length > 0 ? a.text : typeof a.waitForText == "string" ? a.waitForText : "", wantUrl = typeof a.url == "string" && a.url.length > 0 ? a.url : typeof a.waitForUrl == "string" ? a.waitForUrl : "", hasTarget = typeof a.selector == "string" || typeof a.ref == "number" || typeof a.ref == "string";
      if (!hasTarget && !wantText && !wantUrl)
        return await new Promise((r) => setTimeout(r, timeoutMs)), { ok: !0, waitedMs: Date.now() - started };
      for (; Date.now() < deadline; ) {
        if (wantUrl) {
          if (a.exact === !0 ? location.href === wantUrl : location.href.includes(wantUrl)) return { ok: !0, url: redactUrl(location.href), elapsedMs: Date.now() - started };
        } else if (wantText) {
          let scope = hasTarget ? resolve(a) : document.body, txt = normalizeText(scope?.innerText || scope?.textContent || "");
          if (a.exact === !0 ? txt === wantText : txt.includes(wantText)) return { ok: !0, text: wantText, elapsedMs: Date.now() - started };
        } else if (hasTarget) {
          let hit = resolve(a);
          if (hit && isElementVisible(hit)) return { ok: !0, found: !0, elapsedMs: Date.now() - started, ...describeElement(hit) };
        }
        await new Promise((r) => setTimeout(r, 100));
      }
      return { ok: !1, error: `\u7B49\u5F85\u8D85\u65F6\uFF08${timeoutMs}ms\uFF09` };
    }
    async function performAction(action, a) {
      let act = action.toLowerCase();
      if (act === "state" || act === "snapshot") return { ok: !0, state: collectState() };
      if (act === "aria_snapshot") return { ok: !0, ...ariaSnapshot(a) };
      if (act === "scroll" || act === "wheel") {
        let dx = +(a.deltaX ?? a.dx ?? a.x ?? 0), dy = +(a.deltaY ?? a.dy ?? a.y ?? (a.direction === "up" ? -480 : 480));
        return scrollBy({ left: dx, top: dy, behavior: "smooth" }), { ok: !0, scrollX, scrollY };
      }
      if (act === "wait") return waitCondition(a);
      if (act === "get_dom") {
        let root = (typeof a.selector == "string" && a.selector ? queryUnifiedSelector(a.selector) : null) || document.body || document.documentElement;
        if (!root) return { ok: !1, error: "\u9875\u9762\u5C1A\u65E0 DOM \u6839\u8282\u70B9" };
        let maxText = Math.max(200, Math.min(5e4, Number(a.maxText) || 8e3)), maxHtml = Math.max(200, Math.min(8e4, Number(a.maxHtml) || 2e4));
        return {
          ok: !0,
          url: redactUrl(location.href),
          title: document.title,
          text: redactText(root.innerText || root.textContent || "").slice(0, maxText),
          html: redactText(root.outerHTML).slice(0, maxHtml)
        };
      }
      let isKey = act === "press_key" || act === "key", el = resolve(a) || (isKey ? document.activeElement && document.activeElement !== document.body ? document.activeElement : document.body : null);
      if (!el) return { ok: !1, error: "\u672A\u627E\u5230\u76EE\u6807\u9875\u9762\u5143\u7D20\uFF0C\u8BF7\u5237\u65B0\u72B6\u6001\u3002" };
      el.scrollIntoView({ block: "center", inline: "center" });
      let pt = centerOf(el);
      if (act === "click" || act === "dblclick" || act === "rightclick") {
        el.focus?.();
        let button = act === "rightclick" ? 2 : 0;
        return el.dispatchEvent(new MouseEvent("mousedown", { bubbles: !0, cancelable: !0, clientX: pt.x, clientY: pt.y, button })), el.dispatchEvent(new MouseEvent("mouseup", { bubbles: !0, cancelable: !0, clientX: pt.x, clientY: pt.y, button })), act === "rightclick" ? el.dispatchEvent(new MouseEvent("contextmenu", { bubbles: !0, cancelable: !0, clientX: pt.x, clientY: pt.y, button: 2 })) : (el.click(), act === "dblclick" && el.dispatchEvent(new MouseEvent("dblclick", { bubbles: !0, cancelable: !0, clientX: pt.x, clientY: pt.y }))), { ok: !0, point: { x: pt.x, y: pt.y }, text: (el.textContent || "").trim().slice(0, 80) };
      }
      if (act === "hover")
        return el.dispatchEvent(new MouseEvent("mouseover", { bubbles: !0, clientX: pt.x, clientY: pt.y })), el.dispatchEvent(new MouseEvent("mousemove", { bubbles: !0, clientX: pt.x, clientY: pt.y })), { ok: !0, point: { x: pt.x, y: pt.y } };
      if (act === "type" || act === "fill" || act === "input" || act === "clear") {
        let val = act === "clear" ? "" : String(a.text ?? a.value ?? ""), shouldClear = act === "clear" || a.clear === !0 || act === "fill" && a.clear !== !1;
        if (el.focus?.(), el.isContentEditable) {
          let cur = el.textContent ?? "";
          el.textContent = shouldClear ? val : cur + val, el.dispatchEvent(new InputEvent("input", { bubbles: !0, inputType: "insertText", data: val })), el.dispatchEvent(new Event("change", { bubbles: !0 }));
        } else {
          let inp = el, proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype, nextVal = shouldClear ? val : (inp.value ?? "") + val;
          Object.getOwnPropertyDescriptor(proto, "value")?.set?.call(inp, nextVal), el.dispatchEvent(new Event("input", { bubbles: !0 })), el.dispatchEvent(new Event("change", { bubbles: !0 }));
        }
        if (a.submit) {
          let f = el.closest("form");
          f?.requestSubmit ? f.requestSubmit() : f?.submit();
        }
        return { ok: !0, point: { x: pt.x, y: pt.y } };
      }
      if (act === "select" || act === "select_option") {
        let sel = el, wanted = Array.isArray(a.values) ? a.values.map(String) : [String(a.value ?? a.label ?? "")], opts = Array.from(sel.options ?? []), matched = !1;
        for (let opt of opts) {
          let hit = wanted.includes(opt.value) || wanted.includes(opt.text.trim());
          sel.multiple ? opt.selected = hit : hit && !matched && (opt.selected = !0, matched = !0);
        }
        return !matched && !sel.multiple && wanted[0] && (sel.value = wanted[0]), sel.dispatchEvent(new Event("input", { bubbles: !0 })), sel.dispatchEvent(new Event("change", { bubbles: !0 })), { ok: !0, point: { x: pt.x, y: pt.y }, value: sel.value };
      }
      if (isKey) {
        let key = String(a.key ?? "Enter"), init = {
          key,
          bubbles: !0,
          cancelable: !0,
          ctrlKey: !!a.ctrl,
          shiftKey: !!a.shift,
          altKey: !!a.alt,
          metaKey: !!a.meta
        }, kd = new KeyboardEvent("keydown", init), dispatchOk = el.dispatchEvent(kd);
        if (el.dispatchEvent(new KeyboardEvent("keyup", init)), key === "Enter" && dispatchOk && el.tagName === "INPUT" && !a.ctrl && !a.alt && !a.meta) {
          let f = el.closest("form");
          f?.requestSubmit ? f.requestSubmit() : f?.submit();
        }
        return { ok: !0, key, point: { x: pt.x, y: pt.y } };
      }
      return { ok: !1, error: `\u4E0D\u652F\u6301\u7684\u64CD\u4F5C\uFF1A${action}` };
    }
    window.__fufucodeDomAgent = { getState: collectState, peekTarget, prepareTarget, ariaSnapshot, waitCondition, performAction };
  })();
})();
