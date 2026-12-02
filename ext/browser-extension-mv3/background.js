"use strict";
(() => {
  // src/shared/constants.ts
  var NATIVE_HOST_NAME = "sh.fufucode.browser";
  var STORAGE_KEYS = {
    remoteHosts: "fufucode.remoteHosts.v2",
    activeTarget: "fufucode.activeTarget.v2",
    shortcuts: "fufucode.shortcuts.v2",
    sensitiveDomains: "fufucode.sensitiveDomains.v2"
  }, DEFAULT_SENSITIVE_DOMAIN_PATTERNS = [
    "paypal.com",
    "stripe.com",
    "checkout.stripe.com",
    "alipay.com",
    "pay.weixin.qq.com",
    "tenpay.com",
    "unionpay.com",
    "accounts.google.com",
    "login.microsoftonline.com",
    "console.aws.amazon.com",
    "portal.azure.com",
    "console.cloud.google.com",
    "dash.cloudflare.com",
    "*bank*",
    "*.gov",
    "*.gov.*"
  ], SENSITIVE_ACTION_KEYWORDS = [
    "submit",
    "checkout",
    "pay",
    "purchase",
    "order",
    "delete",
    "remove",
    "destroy",
    "transfer",
    "revoke",
    "drop",
    "confirm"
  ];

  // src/shared/redaction.ts
  var SECRET_HEADERS = /* @__PURE__ */ new Set([
    "authorization",
    "proxy-authorization",
    "cookie",
    "set-cookie",
    "x-api-key",
    "x-auth-token",
    "x-csrf-token",
    "x-xsrf-token",
    "x-session-token",
    "x-access-token"
  ]), SECRET_QUERY = /* @__PURE__ */ new Set([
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
  function redactHeaders(headers) {
    let out = {};
    if (!headers) return out;
    let pairs = Array.isArray(headers) ? headers.map((h) => [h.name, h.value]) : Object.entries(headers);
    for (let [k, v] of pairs)
      k && (out[k] = SECRET_HEADERS.has(k.toLowerCase()) ? "[REDACTED]" : redactText(String(v ?? "")));
    return out;
  }
  function isSensitiveUrl(rawUrl, custom = []) {
    if (!rawUrl) return { sensitive: !1 };
    try {
      let { hostname, pathname } = new URL(rawUrl), host = hostname.toLowerCase().replace(/^www\./, ""), target = `${host}${pathname.toLowerCase()}`;
      for (let pat of [...DEFAULT_SENSITIVE_DOMAIN_PATTERNS, ...custom]) {
        let p = pat.trim().toLowerCase();
        if (!p) continue;
        let re = new RegExp(`^${p.replace(/[.+?^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*")}$`, "i");
        if (p.includes("/") ? re.test(target) : re.test(host) || !p.includes("*") && host.endsWith(`.${p}`))
          return { sensitive: !0, matchedPattern: pat };
      }
    } catch {
    }
    return { sensitive: !1 };
  }
  function requiresExtensionConfirmation(p) {
    let act = p.action.toLowerCase(), dom = isSensitiveUrl(p.url, p.customSensitiveDomains);
    if (dom.sensitive) return { required: !0, reason: `\u654F\u611F\u57DF\u540D\u4FDD\u62A4\u547D\u4E2D "${dom.matchedPattern}"` };
    if (act === "evaluate" || act === "eval") return { required: !0, reason: "\u8FDC\u7A0B\u6267\u884C\u9875\u9762 JavaScript (evaluate)" };
    if (act === "submit" || p.argumentsObj?.submit) return { required: !0, reason: "\u89E6\u53D1\u8868\u5355\u63D0\u4EA4 (submit)" };
    if (act === "upload" || act === "file_upload") return { required: !0, reason: "\u4E0A\u4F20\u672C\u5730\u6587\u4EF6" };
    if (act === "click" || act === "press_key" || act === "key") {
      let hint = `${p.selector ?? ""} ${p.targetText ?? ""}`.toLowerCase(), kw = SENSITIVE_ACTION_KEYWORDS.find((w) => hint.includes(w));
      if (kw) return { required: !0, reason: `\u76EE\u6807\u63A7\u4EF6\u542B\u9AD8\u98CE\u9669\u52A8\u4F5C "${kw}"` };
      if (p.targetText && /提交|确认|付款|支付|购买|下单|删除|注销|清空|转账|撤销/.test(p.targetText))
        return { required: !0, reason: `\u76EE\u6807\u6309\u94AE\u542B\u654F\u611F\u52A8\u4F5C "${p.targetText.slice(0, 20)}"` };
    }
    return { required: !1, reason: "" };
  }

  // src/shared/selectors.ts
  function detectDevSiteContext(rawUrl) {
    if (!rawUrl) return null;
    try {
      let u = new URL(rawUrl), host = u.hostname.toLowerCase(), s = u.pathname.split("/").filter(Boolean);
      if ((host === "github.com" || host.endsWith(".github.com")) && s.length >= 4) {
        let [owner, repo, sec, id1, sec2] = s;
        if (sec === "pull") return { provider: "github", kind: "pr", owner, repo, number: id1, label: `PR #${id1} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sec === "issues") return { provider: "github", kind: "issue", owner, repo, number: id1, label: `Issue #${id1} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sec === "actions" && id1 === "runs" && sec2) return { provider: "github", kind: "actions", owner, repo, runId: sec2, label: `Actions #${sec2} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sec === "commit") return { provider: "github", kind: "commit", owner, repo, number: id1.slice(0, 8), label: `Commit ${id1.slice(0, 7)} \xB7 ${owner}/${repo}`, url: rawUrl };
      }
      let dash = s.indexOf("-");
      if (dash >= 2 && s[dash + 2]) {
        let owner = s.slice(0, dash - 1).join("/"), repo = s[dash - 1], sub = s[dash + 1], id = s[dash + 2];
        if (sub === "merge_requests") return { provider: "gitlab", kind: "mr", owner, repo, number: id, label: `MR !${id} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sub === "issues") return { provider: "gitlab", kind: "issue", owner, repo, number: id, label: `Issue #${id} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sub === "pipelines" || sub === "jobs") return { provider: "gitlab", kind: "pipeline", owner, repo, runId: id, label: `GitLab ${sub === "jobs" ? "Job" : "Pipeline"} #${id}`, url: rawUrl };
      }
    } catch {
    }
    return null;
  }

  // src/shared/rpc.ts
  function attachRpcServer(handlers, fallback) {
    chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
      if (!msg || typeof msg != "object" || msg.target === "offscreen") return !1;
      if (typeof msg.$rpc == "string" && msg.$rpc in handlers)
        return Promise.resolve(handlers[msg.$rpc](...Array.isArray(msg.args) ? msg.args : [])).then(($res) => sendResponse({ $res })).catch((e) => sendResponse({ $err: e instanceof Error ? e.message : String(e) })), !0;
      let fb = fallback?.(msg, sender);
      return fb ? (fb.then(sendResponse).catch(
        (e) => sendResponse({ ok: !1, error: e instanceof Error ? e.message : String(e) })
      ), !0) : !1;
    });
  }

  // src/background/native-relay.ts
  var CHUNK_CHARS = 220 * 1024, NativeRelayClient = class {
    port = null;
    pending = /* @__PURE__ */ new Map();
    chunks = /* @__PURE__ */ new Map();
    isConnected = !1;
    error = null;
    onEvent = null;
    onReverseCommand = null;
    onStateChanged = null;
    connect() {
      if (this.port) return !0;
      try {
        let p = chrome.runtime.connectNative(NATIVE_HOST_NAME);
        return this.port = p, this.isConnected = !0, this.error = null, p.onMessage.addListener((raw) => this.onRaw(raw)), p.onDisconnect.addListener(() => {
          let msg = chrome.runtime.lastError?.message || "Native Host \u5DF2\u65AD\u5F00";
          this.port = null, this.isConnected = !1, this.error = msg;
          for (let w of this.pending.values())
            clearTimeout(w.timer), w.reject(new Error(msg));
          this.pending.clear(), this.onStateChanged?.(!1, msg);
        }), this.onStateChanged?.(!0, null), !0;
      } catch (e) {
        return this.isConnected = !1, this.error = e instanceof Error ? e.message : String(e), this.onStateChanged?.(!1, this.error), !1;
      }
    }
    async request(action, params = {}, ms = 25e3) {
      if (!this.port && !this.connect()) throw new Error(this.error || "\u672A\u5B89\u88C5 Fufucode Native Messaging");
      let id = `nm_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 7)}`;
      return new Promise((resolve, reject) => {
        let timer = setTimeout(() => {
          this.pending.delete(id), reject(new Error(`Native "${action}" \u8D85\u65F6`));
        }, ms);
        this.pending.set(id, { resolve: (v) => resolve(v), reject, timer });
        try {
          this.sendChunked({ id, action, params });
        } catch (e) {
          clearTimeout(timer), this.pending.delete(id), reject(e instanceof Error ? e : new Error(String(e)));
        }
      });
    }
    sendReverseResult(requestId, result) {
      if (this.port) try {
        this.sendChunked({ id: `rr_${Date.now()}`, action: "reverseResult", params: { requestId, result } });
      } catch {
      }
    }
    sendChunked(obj) {
      let s = JSON.stringify(obj);
      if (s.length <= CHUNK_CHARS) return this.port.postMessage(obj);
      let id = `c_${Date.now().toString(36)}`;
      for (let off = 0, i = 0; off < s.length; off += CHUNK_CHARS, i++)
        this.port.postMessage({ t: "chunk", id, index: i, data: s.slice(off, off + CHUNK_CHARS), last: off + CHUNK_CHARS >= s.length });
    }
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    onRaw(m) {
      if (!m || typeof m != "object") return;
      if (m.t === "chunk") {
        let b = this.chunks.get(m.id) ?? { parts: /* @__PURE__ */ new Map(), len: 0 };
        if (this.chunks.set(m.id, b), b.parts.set(m.index, m.data), b.len += String(m.data).length, b.len > 16 * 1024 * 1024) return void this.chunks.delete(m.id);
        if (!m.last) return;
        let merged = [...b.parts.entries()].sort((a, x) => a[0] - x[0]).map((x) => x[1]).join("");
        this.chunks.delete(m.id);
        try {
          m = JSON.parse(merged);
        } catch {
          return;
        }
      }
      if (m.t === "relayEvent") return void this.onEvent?.(m);
      if (m.t === "reverseCommand") return void this.onReverseCommand?.(m);
      let w = this.pending.get(m.id);
      w && (clearTimeout(w.timer), this.pending.delete(m.id), m.ok === !1 ? w.reject(new Error(m.error || "\u5931\u8D25")) : w.resolve(m.data ?? m));
    }
  };

  // src/background/remote-relay.ts
  var loadRemoteProfiles = async () => (await chrome.storage.local.get(STORAGE_KEYS.remoteHosts))[STORAGE_KEYS.remoteHosts] ?? [], saveRemoteProfiles = (list) => chrome.storage.local.set({ [STORAGE_KEYS.remoteHosts]: list });
  async function pairHostWithCode(p) {
    let base = p.url.trim().replace(/\/+$/, ""), r = await fetch(`${base}/api/pair`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ code: p.code.trim(), pin: p.code.trim(), label: p.label || "Fufucode Chrome Extension" })
    }), text = await r.text();
    try {
      let d = JSON.parse(text);
      return r.ok && d.ok ? { ok: !0, token: d.token, deviceId: d.deviceId } : { ok: !1, error: d.error || `HTTP ${r.status}` };
    } catch {
      return { ok: !1, error: `HTTP ${r.status}: ${text.slice(0, 100)}` };
    }
  }
  async function discoverAllHosts(nativeRelay2) {
    let hosts = [];
    if (nativeRelay2.connect()) {
      try {
        let res = await nativeRelay2.request("listHosts", {}, 5e3);
        for (let ep of res?.hosts ?? [])
          hosts.push({
            ...ep,
            id: ep.hostId || `${ep.hostType}:${ep.pid}:${ep.port}`,
            label: `[${ep.hostType.toUpperCase()}] ${ep.projectName || ep.projectPath}`,
            url: `http://127.0.0.1:${ep.port}`
          });
      } catch {
      }
      hosts.push({ id: "native:local", hostType: "native", label: "Standalone FUMO (Native)", url: "native://sh.fufucode.browser", token: "", capabilities: ["sessions", "reverse-browser", "git-diff"], isDefaultNative: !0 });
    }
    let saved = await loadRemoteProfiles();
    for (let p of saved) hosts.push({ id: p.id, hostType: "remote", label: p.label || p.url, url: p.url.replace(/\/+$/, ""), token: p.token, capabilities: ["remote", "reverse-browser", "git-diff", "collect"] });
    try {
      let cfgResp = await fetch(chrome.runtime.getURL("config.json"));
      if (cfgResp.ok) {
        let cfg = await cfgResp.json(), cleanUrl = cfg.host?.replace(/\/+$/, "");
        if (cleanUrl && cfg.pin && !hosts.some((h) => h.url === cleanUrl)) {
          let paired = await pairHostWithCode({ url: cleanUrl, code: cfg.pin, label: "Desktop Bridge" }).catch(() => null);
          if (paired?.ok && paired.token) {
            let prof = { id: `legacy:${cleanUrl}`, label: `Desktop (${cleanUrl})`, url: cleanUrl, token: paired.token, deviceId: paired.deviceId, createdAtUtc: (/* @__PURE__ */ new Date()).toISOString() };
            await saveRemoteProfiles([prof, ...saved]), hosts.push({ id: prof.id, hostType: "app", label: prof.label, url: cleanUrl, token: paired.token, capabilities: ["remote", "reverse-browser", "collect"] });
          }
        }
      }
    } catch {
    }
    return hosts;
  }
  async function callHostHttp(ep, method, path, body) {
    let headers = {};
    ep.token && (headers.Authorization = `Bearer ${ep.token}`), body !== void 0 && (headers["Content-Type"] = "application/json");
    let r = await fetch(`${ep.url}${path}`, { method, headers, body: body !== void 0 ? JSON.stringify(body) : void 0 }), raw = await r.text(), data = raw ? (() => {
      try {
        return JSON.parse(raw);
      } catch {
        throw new Error(`HTTP ${r.status}: ${raw.slice(0, 120)}`);
      }
    })() : {};
    if (!r.ok) throw new Error(data.error || `HTTP ${r.status}`);
    return data;
  }
  var toWebSocketUrl = (httpUrl, path) => {
    let u = new URL(httpUrl);
    return u.protocol = u.protocol === "https:" ? "wss:" : "ws:", u.pathname = path, u.toString();
  };

  // src/background/tab-groups.ts
  var tabOwners = /* @__PURE__ */ new Map(), chatGroups = /* @__PURE__ */ new Map(), lastNotifAt = 0, isRestrictedTabUrl = (url) => !url || /^(chrome|edge|about|chrome-extension):|^https:\/\/chrome(webstore\.google\.com|\.google\.com\/webstore)/i.test(url);
  async function notifyUser(title, message, priority = 1) {
    let now = Date.now();
    now - lastNotifAt < 1200 && priority < 2 || (lastNotifAt = now, chrome.notifications.create(`fufu-${now}`, {
      type: "basic",
      iconUrl: chrome.runtime.getURL("icons/icon-128.png"),
      title,
      message: message.slice(0, 300),
      priority
    }, () => void chrome.runtime.lastError));
  }
  async function ensureScriptInjected(tabId, files) {
    let tab = await chrome.tabs.get(tabId);
    if (isRestrictedTabUrl(tab.url)) throw new Error(`\u7CFB\u7EDF\u9875\u9762\u53D7\u4FDD\u62A4\uFF0C\u65E0\u6CD5\u6CE8\u5165\uFF1A${tab.url || "(empty)"}`);
    await chrome.scripting.executeScript({ target: { tabId }, files });
  }
  async function ensureOverlay(tabId) {
    (await chrome.tabs.sendMessage(tabId, { t: "overlay:ping" }).catch(() => null))?.ok || await ensureScriptInjected(tabId, ["content/overlay.js"]);
  }
  var overlayCall = async (tabId, msg) => {
    try {
      return await ensureOverlay(tabId), await chrome.tabs.sendMessage(tabId, msg);
    } catch {
      return null;
    }
  }, setTabOwner = (tabId, chatKey) => void tabOwners.set(tabId, chatKey);
  async function ensureTabInChatGroup(tabId, chatKey, label) {
    try {
      let tab = await chrome.tabs.get(tabId);
      if (isRestrictedTabUrl(tab.url)) return;
      tabOwners.set(tabId, chatKey);
      let gid = chatGroups.get(chatKey);
      if (gid !== void 0)
        try {
          await chrome.tabGroups.get(gid), await chrome.tabs.group({ tabIds: [tabId], groupId: gid });
        } catch {
          gid = void 0, chatGroups.delete(chatKey);
        }
      return gid === void 0 && (gid = await chrome.tabs.group({ tabIds: [tabId], createProperties: { windowId: tab.windowId } }), await chrome.tabGroups.update(gid, { title: `Fufucode \xB7 ${(label || "\u534F\u540C").slice(0, 18)}`, color: "cyan" }), chatGroups.set(chatKey, gid)), (await chrome.tabGroups.get(gid)).title || "Fufucode";
    } catch {
      return;
    }
  }
  async function listOpenTabs() {
    return (await chrome.tabs.query({})).filter((t) => typeof t.id == "number").map((t) => ({
      tabId: t.id,
      title: t.title || t.url || `Tab ${t.id}`,
      url: redactUrl(t.url || ""),
      favIconUrl: t.favIconUrl,
      active: t.active,
      windowId: t.windowId,
      pinned: t.pinned,
      inChatKey: tabOwners.get(t.id) ?? null
    }));
  }
  async function openOrFocusFullTab() {
    let url = chrome.runtime.getURL("panel.html?mode=fulltab"), hit = (await chrome.tabs.query({ url }))[0];
    if (hit?.id !== void 0) {
      let tab = await chrome.tabs.update(hit.id, { active: !0 });
      return tab?.windowId !== void 0 && await chrome.windows.update(tab.windowId, { focused: !0 }).catch(() => {
      }), tab;
    }
    return chrome.tabs.create({ url, active: !0 });
  }
  chrome.tabs.onRemoved.addListener((id) => tabOwners.delete(id));

  // src/background/capture.ts
  var gifFrames = /* @__PURE__ */ new Map(), offscreenInit = null, recordRunScreenshot = (key, url) => {
    let arr = gifFrames.get(key) ?? [];
    arr.push(url), arr.length > 30 && arr.shift(), gifFrames.set(key, arr);
  }, getRunScreenshots = (key) => [...gifFrames.get(key) ?? []];
  async function captureVisibleTabPng(tabId) {
    let tab = await chrome.tabs.get(tabId);
    if (tab.windowId === void 0) throw new Error("\u6807\u7B7E\u9875\u7F3A\u5C11\u6240\u5C5E\u7A97\u53E3");
    await overlayCall(tabId, { t: "overlay:conceal" });
    try {
      return await chrome.tabs.captureVisibleTab(tab.windowId, { format: "png" });
    } finally {
      await overlayCall(tabId, { t: "overlay:reveal" });
    }
  }
  async function cropAndAnnotate(srcUrl, rect, strokes) {
    let bmp = await createImageBitmap(await (await fetch(srcUrl)).blob());
    try {
      let dpr = rect.dpr && rect.dpr > 0 ? rect.dpr : 1, sx = Math.max(0, Math.min(bmp.width - 1, Math.round(rect.x * dpr))), sy = Math.max(0, Math.min(bmp.height - 1, Math.round(rect.y * dpr))), sw = Math.max(1, Math.min(bmp.width - sx, Math.round(rect.width * dpr))), sh = Math.max(1, Math.min(bmp.height - sy, Math.round(rect.height * dpr))), cv = new OffscreenCanvas(sw, sh), ctx = cv.getContext("2d");
      if (ctx.drawImage(bmp, sx, sy, sw, sh, 0, 0, sw, sh), strokes?.length) {
        ctx.lineCap = "round", ctx.lineJoin = "round", ctx.lineWidth = Math.max(2, 3 * dpr);
        for (let s of strokes)
          if (ctx.strokeStyle = s.color || "#4BBCE0", s.kind === "pen" && s.points.length)
            ctx.beginPath(), s.points.forEach((p, i) => ctx[i ? "lineTo" : "moveTo"](p.x * dpr - sx, p.y * dpr - sy)), ctx.stroke();
          else if (s.kind === "rect" && s.points.length >= 2) {
            let [a, b] = s.points;
            ctx.strokeRect(Math.min(a.x, b.x) * dpr - sx, Math.min(a.y, b.y) * dpr - sy, Math.abs(b.x - a.x) * dpr, Math.abs(b.y - a.y) * dpr);
          }
      }
      let buf = await (await cv.convertToBlob({ type: "image/png" })).arrayBuffer(), bytes = new Uint8Array(buf), bin = "";
      for (let i = 0; i < bytes.length; i += 32768) bin += String.fromCharCode(...bytes.subarray(i, i + 32768));
      return `data:image/png;base64,${btoa(bin)}`;
    } finally {
      bmp.close?.();
    }
  }
  async function probeMainWorldFramework(tabId, x, y, selector) {
    try {
      return (await chrome.scripting.executeScript({
        target: { tabId },
        world: "MAIN",
        args: [x, y, selector || ""],
        func: (px, py, sel) => {
          let el = sel && document.querySelector(sel) || document.elementFromPoint(px, py);
          if (!el) return { kind: "unknown", componentChain: [] };
          let chain = [], sourceFile, lineNumber, fk = Object.keys(el).find((k) => k.startsWith("__reactFiber$") || k.startsWith("__reactInternalInstance$")), f = fk ? el[fk] : null;
          if (f) {
            for (let i = 0; i < 24 && f; i++, f = f.return) {
              let t = f.type, n = typeof t == "function" ? t.displayName || t.name : t?.displayName || t?.render?.name;
              n && !chain.includes(n) && chain.push(n), !sourceFile && f._debugSource && (sourceFile = f._debugSource.fileName, lineNumber = f._debugSource.lineNumber);
            }
            return { kind: "react", componentName: chain[0], componentChain: chain, sourceFile, lineNumber };
          }
          let v = el.__vueParentComponent || el.__vue__;
          if (v) {
            for (let i = 0; i < 16 && v; i++, v = v.parent) {
              let n = v.type?.name || v.type?.__name;
              n && !chain.includes(n) && chain.push(n), !sourceFile && v.type?.__file && (sourceFile = v.type.__file);
            }
            return { kind: "vue", componentName: chain[0], componentChain: chain, sourceFile, lineNumber };
          }
          return { kind: "unknown", componentChain: [] };
        }
      }))?.[0]?.result ?? { kind: "unknown", componentChain: [] };
    } catch {
      return { kind: "unknown", componentChain: [] };
    }
  }
  async function runInspectProPick(tabId) {
    await ensureOverlay(tabId);
    let picked = await chrome.tabs.sendMessage(tabId, { t: "overlay:pickElement" });
    if (!picked || picked.cancelled || !picked.rect || !picked.point) return { cancelled: !0 };
    await ensureScriptInjected(tabId, ["content/inspect-pro.js"]);
    let base = (await chrome.scripting.executeScript({ target: { tabId }, args: [{ x: picked.point.x, y: picked.point.y, selector: picked.selector }], func: (p) => window.__fufucodeInspectPro?.(p) ?? null }))?.[0]?.result;
    if (!base) return { cancelled: !0 };
    let [framework, shot] = await Promise.all([probeMainWorldFramework(tabId, picked.point.x, picked.point.y, base.selector), captureVisibleTabPng(tabId)]), screenshotDataUrl = await cropAndAnnotate(shot, { x: Math.max(0, picked.rect.x - 10), y: Math.max(0, picked.rect.y - 10), width: picked.rect.width + 20, height: picked.rect.height + 20, dpr: picked.rect.dpr });
    return { ...base, framework, screenshotDataUrl, screenshotMimeType: "image/png" };
  }
  async function runRegionCapturePick(tabId) {
    await ensureOverlay(tabId);
    let picked = await chrome.tabs.sendMessage(tabId, { t: "overlay:pickRegion" });
    if (!picked || picked.cancelled || !picked.rect) return { cancelled: !0 };
    let shot = await captureVisibleTabPng(tabId);
    return { dataUrl: picked.fullViewport && !picked.strokes?.length ? shot : await cropAndAnnotate(shot, picked.rect, picked.strokes), note: picked.note, rect: picked.rect };
  }
  async function encodeFramesToGif(frames, delayMs = 700, maxWidth = 960) {
    if (!frames.length) throw new Error("\u6682\u65E0\u8FD0\u884C\u622A\u56FE\u53EF\u751F\u6210 GIF");
    await chrome.offscreen.hasDocument() || await (offscreenInit ??= chrome.offscreen.createDocument({ url: "offscreen.html", reasons: [chrome.offscreen.Reason.DOM_SCRAPING], justification: "GIF encode" }).finally(() => {
      offscreenInit = null;
    }));
    let r = await chrome.runtime.sendMessage({ target: "offscreen", t: "gif:encode", frames, delayMs, maxWidth });
    if (!r?.ok || !r.dataUrl) throw new Error(r?.error || "GIF \u7F16\u7801\u5931\u8D25");
    return r.dataUrl;
  }

  // src/background/debugger-host.ts
  var attached = /* @__PURE__ */ new Set(), cErrs = /* @__PURE__ */ new Map(), nErrs = /* @__PURE__ */ new Map(), push = (m, id, v) => {
    let l = m.get(id) ?? [];
    l.push(v), l.length > 80 && l.shift(), m.set(id, l);
  }, getTabDiagnostics = (tabId) => ({ attached: attached.has(tabId), consoleErrors: [...cErrs.get(tabId) ?? []], networkFailures: [...nErrs.get(tabId) ?? []] });
  async function sweepForeignIframes(tabId) {
    await chrome.scripting.executeScript({
      target: { tabId, allFrames: !1 },
      func: () => document.querySelectorAll('iframe[src^="chrome-extension://"]').forEach((f) => {
        (f.getAttribute("src") || "").startsWith(location.origin) || f.style.setProperty("display", "none", "important");
      })
    }).catch(() => {
    });
  }
  async function attachDebuggerWithSweep(tabId) {
    if (attached.has(tabId)) return;
    let t = { tabId };
    for (let ms of [50, 100, 200, 400, -1])
      try {
        await chrome.debugger.attach(t, "1.3"), attached.add(tabId), await Promise.allSettled(["Runtime.enable", "Log.enable", "Network.enable"].map((cmd) => chrome.debugger.sendCommand(t, cmd)));
        return;
      } catch (e) {
        if (ms < 0 || !/chrome-extension:\/\/|different extension/i.test(String(e))) throw e;
        await sweepForeignIframes(tabId), await new Promise((r) => setTimeout(r, ms));
      }
  }
  async function detachDebugger(tabId) {
    attached.delete(tabId) && await chrome.debugger.detach({ tabId }).catch(() => {
    });
  }
  async function toggleErrorCapture(tabId) {
    return attached.has(tabId) ? (await detachDebugger(tabId), !1) : (await attachDebuggerWithSweep(tabId), !0);
  }
  async function evaluateInTabViaDebugger(tabId, expression) {
    await attachDebuggerWithSweep(tabId);
    let res = await chrome.debugger.sendCommand({ tabId }, "Runtime.evaluate", { expression, awaitPromise: !0, returnByValue: !0 });
    if (res.exceptionDetails) throw new Error(res.exceptionDetails.text || "evaluate \u6267\u884C\u5F02\u5E38");
    return res.result?.value ?? res.result?.description ?? null;
  }
  function initDebuggerListeners() {
    chrome.debugger.onDetach.addListener((s) => s.tabId && attached.delete(s.tabId)), chrome.tabs.onRemoved.addListener((id) => {
      attached.delete(id), cErrs.delete(id), nErrs.delete(id);
    }), chrome.debugger.onEvent.addListener((src, method, raw) => {
      let id = src.tabId;
      if (!id || !attached.has(id)) return;
      let p = raw ?? {}, ts = (/* @__PURE__ */ new Date()).toISOString();
      method === "Runtime.exceptionThrown" ? push(cErrs, id, { level: "exception", text: redactText(p.exceptionDetails?.exception?.description || p.exceptionDetails?.text || "Exception"), url: redactUrl(p.exceptionDetails?.url || ""), timestamp: ts }) : method === "Runtime.consoleAPICalled" && (p.type === "error" || p.type === "assert") ? push(cErrs, id, { level: p.type, text: redactText((p.args || []).map((a) => a?.value ?? a?.description ?? "").join(" ")).slice(0, 2e3), timestamp: ts }) : method === "Log.entryAdded" && p.entry?.level === "error" ? push(cErrs, id, { level: "log.error", text: redactText(String(p.entry.text || "")).slice(0, 2e3), url: redactUrl(p.entry.url || ""), timestamp: ts }) : method === "Network.responseReceived" && p.response?.status >= 400 ? push(nErrs, id, { method: "HTTP", url: redactUrl(p.response.url || ""), status: p.response.status, statusText: p.response.statusText, requestHeaders: redactHeaders(p.response.requestHeaders), timestamp: ts }) : method === "Network.loadingFailed" && push(nErrs, id, { method: "NETWORK", url: redactUrl(String(p.requestId || "")), status: 0, statusText: p.errorText || "Failed", timestamp: ts });
    });
  }

  // src/shared/schedules.ts
  var parseHm = (s) => {
    let m = /^(\d{1,2}):(\d{2})$/.exec(s.trim());
    return m ? [Math.min(23, +m[1]), Math.min(59, +m[2])] : [9, 0];
  }, maxDay = (y, m0) => new Date(y, m0 + 1, 0).getDate();
  function computeNextRunMs(s, nowMs = Date.now()) {
    if (!s.enabled) return null;
    if (s.mode === "once" && s.runAtMs && s.runAtMs > nowMs) return s.runAtMs;
    let [h, m] = parseHm(s.time), base = new Date(nowMs);
    if (base.setHours(h, m, 0, 0), s.mode === "once" || s.mode === "daily")
      return base.getTime() <= nowMs && base.setDate(base.getDate() + 1), base.getTime();
    if (s.mode === "weekly") {
      let diff = ((s.dayOfWeek ?? base.getDay()) - base.getDay() + 7) % 7;
      return diff === 0 && base.getTime() <= nowMs && (diff = 7), base.setDate(base.getDate() + diff), base.getTime();
    }
    if (s.mode === "monthly") {
      let dom = Math.min(31, Math.max(1, s.dayOfMonth ?? 1)), cur = new Date(nowMs);
      for (let k = 0; k < 24; k++) {
        let y = cur.getFullYear() + Math.floor((cur.getMonth() + k) / 12), mo = (cur.getMonth() + k) % 12, c = new Date(y, mo, Math.min(dom, maxDay(y, mo)), h, m, 0, 0);
        if (c.getTime() > nowMs) return c.getTime();
      }
    }
    if (s.mode === "yearly") {
      let mo = Math.min(11, Math.max(0, (s.month ?? 1) - 1)), dom = Math.min(31, Math.max(1, s.dayOfMonth ?? 1));
      for (let y = new Date(nowMs).getFullYear(), end = y + 5; y < end; y++) {
        let c = new Date(y, mo, Math.min(dom, maxDay(y, mo)), h, m, 0, 0);
        if (c.getTime() > nowMs) return c.getTime();
      }
    }
    return null;
  }

  // src/background/teach.ts
  var ALARM_PREFIX = "fufucode:sched:", recording = !1, recTabId = null, steps = [], onTeachUpdate = null, setTeachListener = (cb) => {
    onTeachUpdate = cb;
  }, getTeachState = () => ({ recording, recordingTabId: recTabId, steps: [...steps] });
  async function startTeachRecording(tabId) {
    steps = [], recTabId = tabId, recording = !0, await ensureScriptInjected(tabId, ["content/recorder.js"]), await chrome.tabs.sendMessage(tabId, { t: "recorder:start" }), onTeachUpdate?.();
  }
  async function stopTeachRecording() {
    return recording = !1, recTabId !== null && await chrome.tabs.sendMessage(recTabId, { t: "recorder:stop" }).catch(() => {
    }), recTabId = null, onTeachUpdate?.(), [...steps];
  }
  var clearTeachRecording = () => {
    steps = [], onTeachUpdate?.();
  }, appendRecordedStep = (s) => {
    recording && (steps.push(s), steps.length > 200 && steps.shift(), onTeachUpdate?.());
  }, synthesizeShortcutPrompt = (arr, narration) => [
    ...narration.trim() ? ["\u4EFB\u52A1\u8BF4\u660E\uFF1A", narration.trim(), ""] : [],
    "\u8BF7\u6309\u5F55\u5236\u6B65\u9AA4\u5728\u6D4F\u89C8\u5668\u4E2D\u590D\u73B0\u5E76\u9A8C\u8BC1\uFF1A",
    ...arr.map((s, i) => `${i + 1}. ${s.kind} ${s.name ? `"${s.name}" ` : ""}${s.selector ? `(\`${s.selector}\`)` : s.url}${s.value ? ` = \`${s.value}\`` : ""}`)
  ].join(`
`), listShortcuts = async () => (await chrome.storage.local.get(STORAGE_KEYS.shortcuts))[STORAGE_KEYS.shortcuts] ?? [];
  async function saveShortcut(wf) {
    let next = [wf, ...(await listShortcuts()).filter((w) => w.id !== wf.id)];
    return await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next }), await syncAllShortcutAlarms(), next;
  }
  async function deleteShortcut(id) {
    let next = (await listShortcuts()).filter((w) => w.id !== id);
    return await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next }), await syncAllShortcutAlarms(), next;
  }
  async function syncAllShortcutAlarms() {
    let list = await listShortcuts(), keep = /* @__PURE__ */ new Set();
    for (let sc of list) {
      if (!sc.schedule?.enabled) continue;
      let next = computeNextRunMs(sc.schedule);
      if (!next) continue;
      let name = `${ALARM_PREFIX}${sc.id}`;
      keep.add(name), sc.schedule.nextRunMs = next, await chrome.alarms.create(name, { when: next });
    }
    await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: list });
    for (let al of await chrome.alarms.getAll())
      al.name.startsWith(ALARM_PREFIX) && !keep.has(al.name) && await chrome.alarms.clear(al.name);
  }
  function initScheduleListener(onRun) {
    chrome.alarms.onAlarm.addListener(async (alarm) => {
      if (!alarm.name.startsWith(ALARM_PREFIX)) return;
      let sc = (await listShortcuts()).find((w) => `${ALARM_PREFIX}${w.id}` === alarm.name);
      if (sc?.schedule?.enabled) {
        try {
          await notifyUser("Fufucode \u5B9A\u65F6\u4EFB\u52A1\u89E6\u53D1", `/${sc.slash} \xB7 ${sc.title}`, 1), await onRun(sc), sc.schedule.lastRunMs = Date.now(), sc.schedule.lastError = void 0;
        } catch (e) {
          sc.schedule.lastError = e instanceof Error ? e.message : String(e), await notifyUser("\u5B9A\u65F6\u4EFB\u52A1\u5931\u8D25", sc.schedule.lastError, 2);
        }
        sc.schedule.mode === "once" && (sc.schedule.enabled = !1), await saveShortcut(sc);
      }
    });
  }

  // src/background/main.ts
  var nativeRelay = new NativeRelayClient(), panelPorts = /* @__PURE__ */ new Set(), hostsCache = [], selectedHostId = null, activeSessionId = null, activeProjectPath = null, reverseWs = null, reverseHostId = null, lpAbort = null, sessionWs = null, sessionWsKey = null, lastSeqMap = /* @__PURE__ */ new Map(), pendingConfirms = /* @__PURE__ */ new Map(), broadcast = (p) => {
    for (let port of panelPorts) try {
      port.postMessage(p);
    } catch {
      panelPorts.delete(port);
    }
  }, activeTab = async () => (await chrome.tabs.query({ active: !0, lastFocusedWindow: !0 }))[0] ?? null, getHost = () => hostsCache.find((h) => h.id === selectedHostId) ?? hostsCache[0] ?? null, getSensitiveDomains = async () => (await chrome.storage.local.get(STORAGE_KEYS.sensitiveDomains))[STORAGE_KEYS.sensitiveDomains] ?? [];
  async function proxyRpc(method, httpPath, nativeAction, nativeParams = {}, httpBody) {
    hostsCache.length || await refreshHosts();
    let h = getHost();
    if (!h) throw new Error("\u5C1A\u672A\u8FDE\u63A5 Fufucode \u5BBF\u4E3B");
    return h.hostType === "native" ? nativeRelay.request(nativeAction, nativeParams) : callHostHttp(h, method, httpPath, httpBody);
  }
  async function refreshHosts() {
    hostsCache = await discoverAllHosts(nativeRelay);
    let desired = (await chrome.storage.local.get(STORAGE_KEYS.activeTarget))[STORAGE_KEYS.activeTarget]?.hostId;
    (!selectedHostId || !hostsCache.some((h2) => h2.id === selectedHostId)) && (selectedHostId = hostsCache.find((h2) => h2.id === desired)?.id ?? hostsCache.find((h2) => h2.hostType === "app" || h2.hostType === "fui")?.id ?? hostsCache[0]?.id ?? null);
    let h = getHost();
    return h && h.hostType !== "native" ? connectReverse(h) : closeReverse(), hostsCache;
  }
  var closeReverse = () => {
    reverseHostId = null;
    try {
      reverseWs?.close();
    } catch {
    }
    reverseWs = null, lpAbort?.abort(), lpAbort = null;
  }, closeSessionWs = () => {
    sessionWsKey = null;
    try {
      sessionWs?.close();
    } catch {
    }
    sessionWs = null;
  };
  function connectReverse(host) {
    if (!(reverseHostId === host.id && reverseWs && reverseWs.readyState <= WebSocket.OPEN)) {
      closeReverse(), reverseHostId = host.id;
      try {
        let ws = new WebSocket(toWebSocketUrl(host.url, "/api/reverse-browser"), host.token ? ["fufucode", host.token] : ["fufucode"]);
        reverseWs = ws, ws.onopen = async () => {
          let tabs = await listOpenTabs().catch(() => []);
          ws.send(JSON.stringify({ t: "handshake", clientId: `fufucode-ext-${chrome.runtime.id}`, browser: navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome", browserVersion: "MV3", tabCount: tabs.length, activeUrl: tabs.find((t) => t.active)?.url || "", capabilities: ["dom", "screenshot", "debugger", "inspect-pro", "tab-groups"] })), broadcast({ t: "host:reverseState", connected: !0 });
        }, ws.onmessage = (e) => {
          let m = JSON.parse(String(e.data));
          m?.t === "command" && runReverseCommand(m.action, m.arguments ?? {}, async (ok, result, error) => {
            ws.readyState === WebSocket.OPEN ? ws.send(JSON.stringify({ t: "result", id: m.id, ok, result, error })) : await callHostHttp(host, "POST", "/api/result", { id: m.id, ok, result, error }).catch(() => {
            });
          });
        }, ws.onclose = () => {
          reverseWs === ws && (reverseWs = null, broadcast({ t: "host:reverseState", connected: !1 }), reverseHostId === host.id && startLongPoll(host));
        };
      } catch {
        startLongPoll(host);
      }
    }
  }
  function startLongPoll(host) {
    lpAbort?.abort();
    let ac = lpAbort = new AbortController();
    (async () => {
      try {
        await callHostHttp(host, "POST", "/api/extension/handshake", { clientId: `fufucode-ext-${chrome.runtime.id}`, browser: "Chrome", browserVersion: "MV3", capabilities: ["dom", "screenshot"] });
      } catch {
        return;
      }
      for (; !ac.signal.aborted && reverseHostId === host.id; )
        try {
          let r = await fetch(`${host.url}/api/next`, { headers: host.token ? { Authorization: `Bearer ${host.token}` } : {}, signal: ac.signal }), cmd = r.ok ? JSON.parse(await r.text() || "null") : null;
          cmd?.id && await runReverseCommand(cmd.action, cmd.arguments ?? {}, async (ok, result, error) => {
            await callHostHttp(host, "POST", "/api/result", { id: cmd.id, ok, result, error }).catch(() => {
            });
          });
        } catch {
          if (ac.signal.aborted) break;
          await new Promise((r) => setTimeout(r, 2e3));
        }
    })();
  }
  function connectSessionWs(host, sid) {
    if (host.hostType === "native") return;
    let key = `${host.id}:${sid}`;
    if (sessionWsKey === key && sessionWs && sessionWs.readyState <= WebSocket.OPEN) return;
    closeSessionWs(), sessionWsKey = key;
    let u = new URL(toWebSocketUrl(host.url, `/api/sessions/${encodeURIComponent(sid)}/events`)), seq = lastSeqMap.get(sid);
    seq && u.searchParams.set("lastSeq", String(seq));
    let ws = new WebSocket(u.toString(), host.token ? ["fufucode", host.token] : ["fufucode"]);
    sessionWs = ws, ws.onmessage = (e) => {
      let d = JSON.parse(String(e.data));
      typeof d.seq == "number" && lastSeqMap.set(sid, d.seq), broadcast({ t: "relay:frame", sessionId: sid, frame: d });
    }, ws.onclose = () => {
      sessionWs === ws && (sessionWs = null, setTimeout(() => sessionWsKey === key && getHost()?.id === host.id && connectSessionWs(host, sid), 2500));
    };
  }
  async function waitConfirm(tabId, url, action, reason, summary) {
    let confirmId = `c_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`, domain = (() => {
      try {
        return new URL(url).hostname;
      } catch {
        return "unknown";
      }
    })(), request = { confirmId, tabId, url: redactUrl(url), domain, action, reason, summary, createdAtMs: Date.now() };
    await overlayCall(tabId, { t: "overlay:needsYou", label: `\u9700\u8981\u786E\u8BA4\uFF1A${action}` }), await notifyUser("Fufucode \u5B89\u5168\u786E\u8BA4", `${domain}: ${reason}`, 2), broadcast({ t: "reverse:confirmRequested", request });
    try {
      return await new Promise((resolve) => {
        let timer = setTimeout(() => {
          pendingConfirms.delete(confirmId), broadcast({ t: "reverse:confirmClosed", confirmId }), resolve(!1);
        }, 6e4);
        pendingConfirms.set(confirmId, { request, resolve, timer });
      });
    } finally {
      await overlayCall(tabId, { t: "overlay:clearNeedsYou" });
    }
  }
  async function runReverseCommand(action, args, reply) {
    try {
      let tab = typeof args.tabId == "number" ? await chrome.tabs.get(args.tabId).catch(() => null) : await activeTab();
      if (action === "open_url" || action === "navigate") {
        let url = String(args.url || "");
        return /^https?:\/\//i.test(url) ? (tab = !tab?.id || isRestrictedTabUrl(tab.url) ? await chrome.tabs.create({ url, active: !0 }) : await chrome.tabs.update(tab.id, { url }) ?? tab, tab?.id && await ensureTabInChatGroup(tab.id, activeSessionId || "default"), reply(!0, { ok: !0, tabId: tab?.id, url: redactUrl(url) })) : reply(!1, null, "\u4EC5\u5141\u8BB8 http/https \u5730\u5740");
      }
      if (!tab?.id || isRestrictedTabUrl(tab.url)) return reply(!1, null, "\u65E0\u53EF\u7528\u7684\u975E\u53D7\u4FDD\u62A4\u6807\u7B7E\u9875");
      let risk = requiresExtensionConfirmation({ action, argumentsObj: args, url: tab.url, selector: args.selector, targetText: args.targetText, customSensitiveDomains: await getSensitiveDomains() });
      if (risk.required && args.__confirmed !== !0 && !await waitConfirm(tab.id, tab.url || "", action, risk.reason, `${action} ${JSON.stringify(args).slice(0, 120)}`))
        return reply(!1, null, `\u6269\u5C55\u4FA7\u5B89\u5168\u62E6\u622A\uFF1A${risk.reason}`);
      let gLabel = await ensureTabInChatGroup(tab.id, activeSessionId || "default");
      await overlayCall(tab.id, { t: "overlay:showWorking", label: `Fufucode \xB7 ${action}`, groupLabel: gLabel });
      try {
        if (action === "screenshot") {
          let image = await captureVisibleTabPng(tab.id);
          return recordRunScreenshot(activeSessionId || "default", image), reply(!0, { ok: !0, url: redactUrl(tab.url || ""), title: tab.title || "", image });
        }
        if (action === "evaluate") return reply(!0, { ok: !0, value: await evaluateInTabViaDebugger(tab.id, String(args.script || args.expression || "")) });
        await ensureScriptInjected(tab.id, ["content/dom-agent.js"]);
        let res = (await chrome.scripting.executeScript({ target: { tabId: tab.id }, args: [action, args], func: (a, b) => window.__fufucodeDomAgent?.performAction(a, b) }))?.[0]?.result;
        return res?.point && await overlayCall(tab.id, { t: "overlay:pointerClick", x: res.point.x, y: res.point.y, label: action }), reply(res?.ok !== !1, res ?? { ok: !0 }, res?.error);
      } finally {
        await overlayCall(tab.id, { t: "overlay:hideWorking" });
      }
    } catch (e) {
      await reply(!1, null, e instanceof Error ? e.message : String(e));
    }
  }
  async function collectTabMd(tabId) {
    await ensureScriptInjected(tabId, ["content/collector.js"]);
    let col = (await chrome.scripting.executeScript({ target: { tabId }, func: () => window.__fufucodeCollect?.() ?? null }))?.[0]?.result;
    if (!col) throw new Error("\u9875\u9762\u63D0\u7EAF\u5931\u8D25");
    let content = [col.devErrors.length ? `## \u5F00\u53D1\u670D\u52A1\u5668\u62A5\u9519
` + col.devErrors.join(`
`) : "", col.selection ? `## \u9009\u4E2D\u6587\u672C
` + col.selection : "", col.markdown ? `## \u6B63\u6587 Markdown
` + col.markdown : ""].filter(Boolean).join(`

`);
    return { title: col.title, url: col.url, content, devErrors: col.devErrors };
  }
  async function deliverCollect(p) {
    hostsCache.length || await refreshHosts();
    let h = getHost();
    if (!h) throw new Error("\u5F53\u524D\u65E0\u53EF\u7528\u5BBF\u4E3B");
    return h.hostType === "native" ? (broadcast({ t: "draft:collect", payload: { ...p, url: p.url || "" } }), { ok: !0, message: "\u5DF2\u6295\u5165\u4FA7\u680F\u8349\u7A3F" }) : callHostHttp(h, "POST", "/api/extension/collect", { ...p, url: p.url || "", targetSessionId: activeSessionId || void 0 });
  }
  var rpcHandlers = {
    initPanel: async () => {
      let hosts = await refreshHosts(), [tabs, tab, shortcuts, sensitiveDomains] = await Promise.all([listOpenTabs(), activeTab(), listShortcuts(), getSensitiveDomains()]), h = getHost();
      return h && h.hostType !== "native" && activeSessionId && connectSessionWs(h, activeSessionId), { hosts, selectedHostId: h?.id ?? null, activeSessionId, activeProjectPath, nativeConnected: nativeRelay.isConnected, nativeError: nativeRelay.error, tabs, activeTab: tab ? { tabId: tab.id, title: tab.title || "", url: redactUrl(tab.url || ""), siteContext: detectDevSiteContext(tab.url) } : null, teachState: getTeachState(), shortcuts, customSensitiveDomains: sensitiveDomains, pendingConfirmations: [...pendingConfirms.values()].map((x) => x.request) };
    },
    refreshHosts,
    selectHost: async (hostId) => {
      selectedHostId = hostId, await chrome.storage.local.set({ [STORAGE_KEYS.activeTarget]: { hostId, sessionId: activeSessionId } });
      let h = getHost();
      return h && h.hostType !== "native" ? connectReverse(h) : closeReverse(), closeSessionWs(), h;
    },
    pairRemote: async (url, code, label) => {
      let clean = url.trim().replace(/\/+$/, ""), r = await pairHostWithCode({ url: clean, code, label });
      if (!r.ok || !r.token) return { ok: !1, error: r.error || "\u914D\u5BF9\u5931\u8D25" };
      let prof = { id: `remote:${r.deviceId || Date.now()}`, label: label || clean, url: clean, token: r.token, deviceId: r.deviceId, createdAtUtc: (/* @__PURE__ */ new Date()).toISOString() };
      return await saveRemoteProfiles([prof, ...(await loadRemoteProfiles()).filter((x) => x.url !== clean)]), await refreshHosts(), selectedHostId = prof.id, { ok: !0, profile: prof };
    },
    removeRemote: async (id) => {
      await saveRemoteProfiles((await loadRemoteProfiles()).filter((x) => x.id !== id)), await refreshHosts();
    },
    workspaceTree: () => proxyRpc("GET", "/api/workspace/tree", "workspaceTree"),
    getModels: (sessionId) => proxyRpc("GET", `/api/models?sessionId=${encodeURIComponent(sessionId || "")}`, "getModels", { sessionId }),
    createSession: async (project, name, backend) => {
      let snap = await proxyRpc("POST", "/api/sessions", "createSession", { project, backend, name }, { project, backend, name });
      if (snap?.session?.id) {
        activeSessionId = snap.session.id, activeProjectPath = snap.session.projectPath ?? null;
        let h = getHost();
        h && h.hostType !== "native" && connectSessionWs(h, activeSessionId);
      }
      return snap;
    },
    openSession: async (sessionId) => {
      let snap = await proxyRpc("GET", `/api/sessions/${encodeURIComponent(sessionId)}/snapshot`, "openSession", { sessionId });
      activeSessionId = sessionId, activeProjectPath = snap?.session?.projectPath ?? null, await chrome.storage.local.set({ [STORAGE_KEYS.activeTarget]: { hostId: selectedHostId, sessionId } });
      let h = getHost();
      return h && h.hostType !== "native" && connectSessionWs(h, sessionId), snap;
    },
    getEntries: (sessionId, before = "", limit = 30) => proxyRpc("GET", `/api/sessions/${encodeURIComponent(sessionId)}/entries?before=${encodeURIComponent(before)}&limit=${limit}`, "getEntries", { sessionId, before, limit }),
    patchSession: (sessionId, name, archived) => proxyRpc("PATCH", `/api/sessions/${encodeURIComponent(sessionId)}`, "patchSession", { sessionId, name, archived }, { name, archived }),
    forkSession: (sessionId, entryId) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/fork`, "forkSession", { sessionId, entryId }, { entryId }),
    deleteSession: async (sessionId) => {
      await proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}`, "deleteSession", { sessionId }), activeSessionId === sessionId && (activeSessionId = null);
    },
    sendPrompt: (sessionId, text, images = [], steer = !1, followUp = !1) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/${steer ? "steer" : "prompt"}`, steer ? "steer" : "prompt", { sessionId, text, images, steer, followUp }, { text, images, steer, followUp }),
    stopSession: (sessionId) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/stop`, "stop", { sessionId }),
    dequeueLast: (sessionId) => proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}/queue/last`, "dequeueLast", { sessionId }),
    setModel: (sessionId, provider, modelId) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/model`, "setModel", { sessionId, provider, modelId }, { provider, modelId }),
    setThinking: (sessionId, level) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/thinking`, "setThinking", { sessionId, level }, { level }),
    setMode: (sessionId, mode) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/mode`, "setMode", { sessionId, mode }, { mode }),
    compactSession: (sessionId, force = !1) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/compact`, "compact", { sessionId, force }, { force }),
    uiResponse: (sessionId, requestId, decision, value, cancelled = !1) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/ui-response`, "uiResponse", { sessionId, requestId, decision, value, cancelled }, { requestId, decision, value, cancelled }),
    gitChanges: (project) => proxyRpc("GET", `/api/git/changes?project=${encodeURIComponent(project)}`, "gitChanges", { project }),
    gitDiff: (project, file) => proxyRpc("GET", `/api/git/diff?project=${encodeURIComponent(project)}&file=${encodeURIComponent(file)}`, "gitDiff", { project, file }),
    listTabs: listOpenTabs,
    takeOverTab: async (tabId, chatKey, label) => (setTabOwner(tabId, chatKey), await ensureTabInChatGroup(tabId, chatKey, label), listOpenTabs()),
    inspectPro: async (tabId) => runInspectProPick(tabId ?? (await activeTab())?.id ?? (() => {
      throw new Error("\u65E0\u6D3B\u52A8\u6807\u7B7E\u9875");
    })()),
    captureRegion: async (tabId) => runRegionCapturePick(tabId ?? (await activeTab())?.id ?? (() => {
      throw new Error("\u65E0\u6D3B\u52A8\u6807\u7B7E\u9875");
    })()),
    collectMarkdown: async (tabId) => collectTabMd(tabId ?? (await activeTab())?.id ?? (() => {
      throw new Error("\u65E0\u6D3B\u52A8\u6807\u7B7E\u9875");
    })()),
    toggleErrorCapture: async (tabId) => {
      let id = tabId ?? (await activeTab())?.id;
      if (!id) throw new Error("\u65E0\u6D3B\u52A8\u6807\u7B7E\u9875");
      return { attached: await toggleErrorCapture(id), diagnostics: getTabDiagnostics(id) };
    },
    getDiagnostics: async (tabId) => getTabDiagnostics(tabId ?? (await activeTab())?.id ?? -1),
    panelCollect: deliverCollect,
    startTeach: async () => {
      let t = await activeTab();
      if (!t?.id) throw new Error("\u8BF7\u6253\u5F00\u76EE\u6807\u7F51\u9875");
      return await startTeachRecording(t.id), getTeachState();
    },
    stopTeach: stopTeachRecording,
    clearTeach: clearTeachRecording,
    saveShortcut: async (sc) => saveShortcut({
      id: sc.id || `sc_${Date.now().toString(36)}`,
      slash: String(sc.slash || "workflow").replace(/^\/+/, ""),
      title: sc.title || "\u5DE5\u4F5C\u6D41",
      domain: sc.domain || "*",
      prompt: sc.prompt || synthesizeShortcutPrompt(sc.steps || [], sc.narration || ""),
      steps: sc.steps,
      narration: sc.narration,
      schedule: sc.schedule,
      createdAtMs: sc.createdAtMs || Date.now(),
      updatedAtMs: Date.now()
    }),
    deleteShortcut,
    exportGif: async (sessionKey) => {
      let frames = getRunScreenshots(sessionKey || "default");
      return { dataUrl: await encodeFramesToGif(frames), frameCount: frames.length };
    },
    decideConfirm: (confirmId, approved) => {
      let p = pendingConfirms.get(confirmId);
      return p ? (clearTimeout(p.timer), pendingConfirms.delete(confirmId), broadcast({ t: "reverse:confirmClosed", confirmId }), p.resolve(approved), !0) : !1;
    },
    setSensitiveDomains: (patterns) => chrome.storage.local.set({ [STORAGE_KEYS.sensitiveDomains]: patterns }),
    openFullTab: openOrFocusFullTab
  };
  chrome.sidePanel?.setPanelBehavior?.({ openPanelOnActionClick: !0 }).catch(() => {
  });
  initDebuggerListeners();
  setTeachListener(() => broadcast({ t: "teach:state", state: getTeachState() }));
  nativeRelay.onStateChanged = (connected, error) => broadcast({ t: "native:state", connected, error });
  nativeRelay.onEvent = (ev) => {
    lastSeqMap.set(ev.sessionId, ev.seq), broadcast({ t: "relay:frame", sessionId: ev.sessionId, frame: { seq: ev.seq, t: ev.eventType, payload: ev.payload, ts: ev.timestampUtc } });
  };
  nativeRelay.onReverseCommand = (cmd) => void runReverseCommand(cmd.action, cmd.arguments ?? {}, async (ok, res, err) => nativeRelay.sendReverseResult(cmd.id, ok ? res : { ok: !1, error: err }));
  chrome.runtime.onConnect.addListener((port) => {
    port.name === "fufucode-panel" && (panelPorts.add(port), port.onDisconnect.addListener(() => panelPorts.delete(port)));
  });
  chrome.tabs.onActivated.addListener((i) => chrome.tabs.get(i.tabId).then((t) => broadcast({ t: "tab:activeChanged", tab: { tabId: t.id, title: t.title || "", url: redactUrl(t.url || ""), siteContext: detectDevSiteContext(t.url) } })).catch(() => {
  }));
  attachRpcServer(rpcHandlers, async (msg) => {
    if (msg.t === "overlay:stopRequested" && activeSessionId)
      return await rpcHandlers.stopSession(activeSessionId).catch(() => {
      }), { ok: !0 };
    if (msg.t === "recorder:step")
      return appendRecordedStep(msg.step), { ok: !0 };
  });
  var triggerCmdOrMenu = async (kind, tab, selText) => {
    if (!(!tab.id || isRestrictedTabUrl(tab.url)))
      if (kind === "capture-region") {
        let c = await runRegionCapturePick(tab.id);
        !c.cancelled && c.dataUrl && broadcast({ t: "draft:attachment", dataUrl: c.dataUrl, note: c.note || "", title: tab.title || "", url: redactUrl(tab.url || "") });
      } else if (kind === "inspect-element") {
        let i = await runInspectProPick(tab.id);
        "cancelled" in i || broadcast({ t: "draft:inspect", inspect: i });
      } else kind === "send-selection" && selText ? await deliverCollect({ title: tab.title || "\u9009\u4E2D", url: redactUrl(tab.url || ""), kind: "\u5212\u8BCD", content: redactText(selText) }) : kind === "collect-page" && await deliverCollect({ ...await collectTabMd(tab.id), kind: "\u6574\u9875 Markdown" });
  };
  chrome.commands.onCommand.addListener(async (cmd) => {
    if (cmd === "open-fulltab") return void openOrFocusFullTab();
    let t = await activeTab();
    t && triggerCmdOrMenu(cmd, t).catch((e) => notifyUser("\u64CD\u4F5C\u5931\u8D25", String(e), 2));
  });
  var regMenus = () => chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: "send-selection", title: "\u53D1\u9001\u9009\u4E2D\u5185\u5BB9\u5230 Fufucode", contexts: ["selection"] }), chrome.contextMenus.create({ id: "collect-page", title: "\u91C7\u96C6\u6574\u9875 Markdown \u5230 Fufucode", contexts: ["page"] }), chrome.contextMenus.create({ id: "inspect-element", title: "Inspect Pro \u62FE\u53D6\u5143\u7D20", contexts: ["page", "selection"] }), chrome.contextMenus.create({ id: "capture-region", title: "\u533A\u57DF\u622A\u56FE\u4E0E\u6807\u6CE8", contexts: ["page"] });
  });
  chrome.runtime.onInstalled.addListener(regMenus);
  chrome.runtime.onStartup.addListener(regMenus);
  chrome.contextMenus.onClicked.addListener((info, tab) => tab && void triggerCmdOrMenu(String(info.menuItemId), tab, info.selectionText).catch((e) => notifyUser("\u91C7\u96C6\u5931\u8D25", String(e), 2)));
  initScheduleListener(async (sc) => {
    if (!activeSessionId) throw new Error("\u672A\u6253\u5F00\u6D3B\u52A8\u4F1A\u8BDD");
    let t = await activeTab(), pre = t ? `<chrome-tab id="${t.id}" title="${t.title || ""}" url="${redactUrl(t.url || "")}" />

` : "";
    await rpcHandlers.sendPrompt(activeSessionId, pre + sc.prompt);
  });
  syncAllShortcutAlarms();
  refreshHosts();
})();
