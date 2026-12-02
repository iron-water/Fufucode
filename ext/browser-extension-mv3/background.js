"use strict";
(() => {
  // src/shared/constants.ts
  var NATIVE_HOST_NAME = "sh.fufucode.browser";
  var STORAGE_KEYS = {
    remoteHosts: "fufucode.remoteHosts.v2",
    activeTarget: "fufucode.activeTarget.v2",
    shortcuts: "fufucode.shortcuts.v2",
    sensitiveDomains: "fufucode.sensitiveDomains.v2",
    teachNarration: "fufucode.teachNarration.v2",
    siteSuggestions: "fufucode.siteSuggestions.v2",
    preferences: "fufucode.preferences.v2",
    tabGroupsState: "fufucode.tabGroupsState.v2",
    activePanelTab: "fufucode.panelUiState.v2"
  };
  var DEFAULT_SENSITIVE_DOMAIN_PATTERNS = [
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
  ];
  var SENSITIVE_ACTION_KEYWORDS = [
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
  var SENSITIVE_HEADER_NAMES = /* @__PURE__ */ new Set([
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
  ]);
  var SENSITIVE_QUERY_KEYS = /* @__PURE__ */ new Set([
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
  function redactText(input) {
    if (!input) return input;
    let out = input;
    out = out.replace(/\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*/gi, "$1 [REDACTED]");
    out = out.replace(/\b(sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{24,}|AKIA[0-9A-Z]{16})\b/g, "[REDACTED_TOKEN]");
    out = out.replace(
      /("(?:password|passwd|secret|token|apiKey|api_key|accessToken|access_token|refreshToken|authorization|cookie)"\s*:\s*")([^"]*)(")/gi,
      "$1[REDACTED]$3"
    );
    out = out.replace(/(https?:\/\/)([^/\s:@]+):([^/\s@]+)@/gi, "$1[REDACTED]:[REDACTED]@");
    return out;
  }
  function redactUrl(rawUrl) {
    if (!rawUrl) return rawUrl;
    try {
      const parsed = new URL(rawUrl);
      if (parsed.username || parsed.password) {
        parsed.username = parsed.username ? "[REDACTED]" : "";
        parsed.password = parsed.password ? "[REDACTED]" : "";
      }
      for (const key of Array.from(parsed.searchParams.keys())) {
        if (SENSITIVE_QUERY_KEYS.has(key.toLowerCase())) {
          parsed.searchParams.set(key, "[REDACTED]");
        }
      }
      return redactText(parsed.toString());
    } catch {
      return redactText(rawUrl);
    }
  }
  function redactHeaders(headers) {
    const result = {};
    if (!headers) return result;
    if (Array.isArray(headers)) {
      for (const h of headers) {
        if (!h?.name) continue;
        const lower = h.name.toLowerCase();
        result[h.name] = SENSITIVE_HEADER_NAMES.has(lower) ? "[REDACTED]" : redactText(String(h.value ?? ""));
      }
      return result;
    }
    for (const [k, v] of Object.entries(headers)) {
      const lower = k.toLowerCase();
      result[k] = SENSITIVE_HEADER_NAMES.has(lower) ? "[REDACTED]" : redactText(String(v ?? ""));
    }
    return result;
  }
  function wildcardDomainMatches(hostname, pathname, pattern) {
    const cleanHost = hostname.toLowerCase().replace(/^www\./, "");
    const fullTarget = `${cleanHost}${pathname.toLowerCase()}`;
    const raw = pattern.trim().toLowerCase();
    if (!raw) return false;
    const escaped = raw.replace(/[.+?^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*");
    const re = new RegExp(`^${escaped}$`, "i");
    if (raw.includes("/")) return re.test(fullTarget);
    if (re.test(cleanHost)) return true;
    if (!raw.includes("*")) {
      return cleanHost === raw || cleanHost.endsWith(`.${raw}`);
    }
    return false;
  }
  function isSensitiveUrl(rawUrl, customPatterns = []) {
    if (!rawUrl) return { sensitive: false };
    try {
      const parsed = new URL(rawUrl);
      const patterns = [...DEFAULT_SENSITIVE_DOMAIN_PATTERNS, ...customPatterns];
      for (const pat of patterns) {
        if (wildcardDomainMatches(parsed.hostname, parsed.pathname, pat)) {
          return { sensitive: true, matchedPattern: pat };
        }
      }
      return { sensitive: false };
    } catch {
      return { sensitive: false };
    }
  }
  function requiresExtensionConfirmation(params) {
    const action = params.action.toLowerCase();
    const domainCheck = isSensitiveUrl(params.url, params.customSensitiveDomains);
    if (domainCheck.sensitive) {
      return {
        required: true,
        reason: `\u654F\u611F\u57DF\u540D\u4FDD\u62A4\u547D\u4E2D\u89C4\u5219 "${domainCheck.matchedPattern}"`
      };
    }
    if (action === "evaluate" || action === "eval") {
      return { required: true, reason: "\u8FDC\u7A0B\u6267\u884C\u4EFB\u610F\u9875\u9762 JavaScript (evaluate)" };
    }
    if (action === "submit" || Boolean(params.argumentsObj?.submit)) {
      return { required: true, reason: "\u89E6\u53D1\u8868\u5355\u63D0\u4EA4\u64CD\u4F5C (submit)" };
    }
    if (action === "upload" || action === "file_upload") {
      return { required: true, reason: "\u5411\u7F51\u9875\u4E0A\u4F20\u672C\u5730\u6587\u4EF6" };
    }
    if (action === "click" || action === "press_key" || action === "key") {
      const textHint = `${params.selector ?? ""} ${params.targetText ?? ""}`.toLowerCase();
      for (const kw of SENSITIVE_ACTION_KEYWORDS) {
        if (textHint.includes(kw)) {
          return { required: true, reason: `\u76EE\u6807\u63A7\u4EF6\u5305\u542B\u654F\u611F\u52A8\u4F5C\u8BCD "${kw}"` };
        }
      }
      if (params.targetText && /提交|确认|付款|支付|购买|下单|删除|注销|清空|转账|撤销/.test(params.targetText)) {
        return { required: true, reason: `\u76EE\u6807\u6309\u94AE\u5305\u542B\u9AD8\u98CE\u9669\u4E2D\u6587\u52A8\u4F5C "${params.targetText.slice(0, 24)}"` };
      }
    }
    return { required: false, reason: "" };
  }

  // src/shared/selectors.ts
  function detectDevSiteContext(rawUrl) {
    if (!rawUrl) return null;
    let parsed;
    try {
      parsed = new URL(rawUrl);
    } catch {
      return null;
    }
    const host = parsed.hostname.toLowerCase();
    const segments = parsed.pathname.split("/").filter(Boolean);
    if (host === "github.com" || host.endsWith(".github.com")) {
      if (segments.length < 2) return null;
      const [owner, repo, section, id1, section2, id2] = segments;
      if (section === "pull" && id1) {
        return {
          provider: "github",
          kind: "pr",
          owner,
          repo,
          number: id1,
          label: `PR #${id1} \xB7 ${owner}/${repo}`,
          url: rawUrl
        };
      }
      if (section === "issues" && id1) {
        return {
          provider: "github",
          kind: "issue",
          owner,
          repo,
          number: id1,
          label: `Issue #${id1} \xB7 ${owner}/${repo}`,
          url: rawUrl
        };
      }
      if (section === "actions" && id1 === "runs" && section2) {
        return {
          provider: "github",
          kind: "actions",
          owner,
          repo,
          runId: section2,
          jobId: segments[5] === "job" ? segments[6] : id2 === "job" ? segments[6] : void 0,
          label: `Actions Run #${section2} \xB7 ${owner}/${repo}`,
          url: rawUrl
        };
      }
      if (section === "commit" && id1) {
        return {
          provider: "github",
          kind: "commit",
          owner,
          repo,
          number: id1.slice(0, 8),
          label: `Commit ${id1.slice(0, 7)} \xB7 ${owner}/${repo}`,
          url: rawUrl
        };
      }
      return null;
    }
    const dashIdx = segments.indexOf("-");
    if (dashIdx >= 2) {
      const owner = segments.slice(0, dashIdx - 1).join("/");
      const repo = segments[dashIdx - 1];
      const sub = segments[dashIdx + 1];
      const item = segments[dashIdx + 2];
      if (sub === "merge_requests" && item) {
        return {
          provider: "gitlab",
          kind: "mr",
          owner,
          repo,
          number: item,
          label: `MR !${item} \xB7 ${owner}/${repo}`,
          url: rawUrl
        };
      }
      if (sub === "issues" && item) {
        return {
          provider: "gitlab",
          kind: "issue",
          owner,
          repo,
          number: item,
          label: `Issue #${item} \xB7 ${owner}/${repo}`,
          url: rawUrl
        };
      }
      if ((sub === "pipelines" || sub === "jobs") && item) {
        return {
          provider: "gitlab",
          kind: "pipeline",
          owner,
          repo,
          runId: item,
          label: `GitLab ${sub === "jobs" ? "Job" : "Pipeline"} #${item}`,
          url: rawUrl
        };
      }
    }
    return null;
  }

  // src/background/native-relay.ts
  var MAX_CHUNK_CHARS = 220 * 1024;
  var NativeRelayClient = class {
    port = null;
    pending = /* @__PURE__ */ new Map();
    inboundChunks = /* @__PURE__ */ new Map();
    available = false;
    lastError = null;
    reconnectTimer = null;
    onEvent = null;
    onReverseCommand = null;
    onStateChanged = null;
    get isConnected() {
      return this.port !== null && this.available;
    }
    get error() {
      return this.lastError;
    }
    connect() {
      if (this.port) return true;
      try {
        const p = chrome.runtime.connectNative(NATIVE_HOST_NAME);
        this.port = p;
        this.available = true;
        this.lastError = null;
        p.onMessage.addListener((raw) => this.handleRawMessage(raw));
        p.onDisconnect.addListener(() => {
          const msg = chrome.runtime.lastError?.message || "Native Messaging \u5BBF\u4E3B\u5DF2\u65AD\u5F00\u8FDE\u63A5";
          this.port = null;
          this.available = false;
          this.lastError = msg;
          for (const [, waiter] of this.pending) {
            clearTimeout(waiter.timer);
            waiter.reject(new Error(msg));
          }
          this.pending.clear();
          this.onStateChanged?.(false, msg);
        });
        this.onStateChanged?.(true, null);
        return true;
      } catch (err) {
        this.available = false;
        this.lastError = err instanceof Error ? err.message : String(err);
        this.onStateChanged?.(false, this.lastError);
        return false;
      }
    }
    scheduleReconnect(delayMs = 3e3) {
      if (this.reconnectTimer) return;
      this.reconnectTimer = setTimeout(() => {
        this.reconnectTimer = null;
        this.connect();
      }, delayMs);
    }
    async request(action, params = {}, timeoutMs = 25e3) {
      if (!this.port && !this.connect()) {
        throw new Error(this.lastError || "\u672A\u68C0\u6D4B\u5230\u672C\u673A Fufucode Native Messaging \u6CE8\u518C\u3002");
      }
      const id = `nm_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 8)}`;
      return await new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
          this.pending.delete(id);
          reject(new Error(`Native Messaging \u8BF7\u6C42 "${action}" \u8D85\u65F6\u3002`));
        }, timeoutMs);
        this.pending.set(id, {
          resolve: (val) => resolve(val),
          reject,
          timer
        });
        try {
          this.postChunkSafe({ id, action, params });
        } catch (err) {
          clearTimeout(timer);
          this.pending.delete(id);
          reject(err instanceof Error ? err : new Error(String(err)));
        }
      });
    }
    sendReverseResult(requestId, result) {
      if (!this.port) return;
      try {
        this.postChunkSafe({
          id: `rr_${Date.now().toString(36)}`,
          action: "reverseResult",
          params: { requestId, result }
        });
      } catch {
      }
    }
    postChunkSafe(obj) {
      if (!this.port) throw new Error("Native Messaging \u672A\u8FDE\u63A5\u3002");
      const json = JSON.stringify(obj);
      if (json.length <= MAX_CHUNK_CHARS) {
        this.port.postMessage(obj);
        return;
      }
      const chunkId = `out_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`;
      let idx = 0;
      for (let offset = 0; offset < json.length; offset += MAX_CHUNK_CHARS) {
        const slice = json.slice(offset, offset + MAX_CHUNK_CHARS);
        const last = offset + MAX_CHUNK_CHARS >= json.length;
        this.port.postMessage({ t: "chunk", id: chunkId, index: idx++, data: slice, last });
      }
    }
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    handleRawMessage(raw) {
      if (!raw || typeof raw !== "object") return;
      if (raw.t === "chunk") {
        const id = String(raw.id || "");
        const data = String(raw.data || "");
        const idx = Number(raw.index || 0);
        const last = Boolean(raw.last);
        let buf = this.inboundChunks.get(id);
        if (!buf) {
          buf = { parts: /* @__PURE__ */ new Map(), totalChars: 0 };
          this.inboundChunks.set(id, buf);
        }
        buf.parts.set(idx, data);
        buf.totalChars += data.length;
        if (buf.totalChars > 16 * 1024 * 1024) {
          this.inboundChunks.delete(id);
          return;
        }
        if (!last) return;
        const merged = Array.from(buf.parts.entries()).sort((a, b) => a[0] - b[0]).map((e) => e[1]).join("");
        this.inboundChunks.delete(id);
        try {
          this.dispatchEnvelope(JSON.parse(merged));
        } catch {
        }
        return;
      }
      this.dispatchEnvelope(raw);
    }
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    dispatchEnvelope(msg) {
      if (!msg || typeof msg !== "object") return;
      if (msg.t === "relayEvent") {
        this.onEvent?.(msg);
        return;
      }
      if (msg.t === "reverseCommand") {
        this.onReverseCommand?.(msg);
        return;
      }
      if (typeof msg.id === "string") {
        const waiter = this.pending.get(msg.id);
        if (waiter) {
          clearTimeout(waiter.timer);
          this.pending.delete(msg.id);
          if (msg.ok === false) {
            waiter.reject(new Error(msg.error || "Native Host \u6267\u884C\u5931\u8D25\u3002"));
          } else {
            waiter.resolve(msg.data ?? msg);
          }
        }
      }
    }
  };

  // src/background/remote-relay.ts
  async function readBootstrapConfig() {
    try {
      const resp = await fetch(chrome.runtime.getURL("config.json"));
      if (!resp.ok) return null;
      return await resp.json();
    } catch {
      return null;
    }
  }
  async function loadRemoteProfiles() {
    const data = await chrome.storage.local.get(STORAGE_KEYS.remoteHosts);
    return Array.isArray(data[STORAGE_KEYS.remoteHosts]) ? data[STORAGE_KEYS.remoteHosts] : [];
  }
  async function saveRemoteProfiles(list) {
    await chrome.storage.local.set({ [STORAGE_KEYS.remoteHosts]: list });
  }
  async function pairHostWithCode(params) {
    const base = params.url.trim().replace(/\/+$/, "");
    const resp = await fetch(`${base}/api/pair`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        code: params.code.trim(),
        pin: params.code.trim(),
        label: params.label || "Fufucode Chrome Extension"
      })
    });
    const text = await resp.text();
    try {
      const parsed = JSON.parse(text);
      if (!resp.ok || !parsed.ok) {
        return { ok: false, error: parsed.error || `HTTP ${resp.status}` };
      }
      return { ok: true, token: parsed.token, deviceId: parsed.deviceId };
    } catch {
      return { ok: false, error: `HTTP ${resp.status}: ${text.slice(0, 120)}` };
    }
  }
  async function discoverAllHosts(nativeRelay2) {
    const hosts = [];
    if (nativeRelay2.connect()) {
      try {
        const res = await nativeRelay2.request("listHosts", {}, 5e3);
        for (const ep of res?.hosts ?? []) {
          hosts.push({
            id: ep.hostId || `${ep.hostType}:${ep.pid}:${ep.port}`,
            hostType: ep.hostType,
            pid: ep.pid,
            hostId: ep.hostId,
            label: `[${ep.hostType.toUpperCase()}] ${ep.projectName || ep.projectPath}`,
            projectPath: ep.projectPath,
            projectName: ep.projectName,
            sessionId: ep.sessionId,
            sessionTitle: ep.sessionTitle,
            url: `http://127.0.0.1:${ep.port}`,
            token: ep.token,
            capabilities: ep.capabilities ?? [],
            startedAtUtc: ep.startedAtUtc
          });
        }
      } catch {
      }
      hosts.push({
        id: "native:local",
        hostType: "native",
        label: "Standalone FUMO (Native Messaging)",
        url: "native://sh.fufucode.browser",
        token: "",
        capabilities: ["sessions", "reverse-browser", "git-diff"],
        isDefaultNative: true
      });
    }
    const saved = await loadRemoteProfiles();
    for (const p of saved) {
      hosts.push({
        id: p.id,
        hostType: "remote",
        label: p.label || p.url,
        url: p.url.replace(/\/+$/, ""),
        token: p.token,
        capabilities: ["remote", "reverse-browser", "git-diff", "collect"]
      });
    }
    const cfg = await readBootstrapConfig();
    if (cfg?.host) {
      const cleanUrl = cfg.host.replace(/\/+$/, "");
      const alreadyPresent = hosts.some((h) => h.url === cleanUrl);
      if (!alreadyPresent && cfg.pin) {
        try {
          const paired = await pairHostWithCode({
            url: cleanUrl,
            code: cfg.pin,
            label: "Fufucode Desktop Bridge (config.json)"
          });
          if (paired.ok && paired.token) {
            const profile = {
              id: `legacy:${cleanUrl}`,
              label: `Desktop (${cleanUrl})`,
              url: cleanUrl,
              token: paired.token,
              deviceId: paired.deviceId,
              createdAtUtc: (/* @__PURE__ */ new Date()).toISOString()
            };
            const updated = [profile, ...saved.filter((x) => x.url !== cleanUrl)];
            await saveRemoteProfiles(updated);
            hosts.push({
              id: profile.id,
              hostType: "app",
              label: profile.label,
              url: cleanUrl,
              token: paired.token,
              capabilities: ["remote", "reverse-browser", "collect"]
            });
          }
        } catch {
        }
      }
    }
    return hosts;
  }
  async function callHostHttp(endpoint, method, path, body) {
    const headers = {};
    if (endpoint.token) headers["Authorization"] = `Bearer ${endpoint.token}`;
    if (body !== void 0) headers["Content-Type"] = "application/json";
    const resp = await fetch(`${endpoint.url}${path}`, {
      method,
      headers,
      body: body !== void 0 ? JSON.stringify(body) : void 0
    });
    const raw = await resp.text();
    let data = {};
    if (raw) {
      try {
        data = JSON.parse(raw);
      } catch {
        throw new Error(`HTTP ${resp.status}: ${raw.slice(0, 160)}`);
      }
    }
    if (!resp.ok) {
      throw new Error(data.error || `HTTP ${resp.status}`);
    }
    return data;
  }
  function toWebSocketUrl(httpBaseUrl, wsPath) {
    const url = new URL(httpBaseUrl);
    url.protocol = url.protocol === "https:" ? "wss:" : "ws:";
    url.pathname = wsPath;
    return url.toString();
  }

  // src/background/tab-groups.ts
  var tabOwners = /* @__PURE__ */ new Map();
  var chatGroups = /* @__PURE__ */ new Map();
  function isRestrictedTabUrl(url) {
    if (!url) return true;
    return url.startsWith("chrome://") || url.startsWith("edge://") || url.startsWith("about:") || url.startsWith("chrome-extension://") || url.startsWith("https://chromewebstore.google.com/") || url.startsWith("https://chrome.google.com/webstore");
  }
  function setTabOwner(tabId, chatKey) {
    tabOwners.set(tabId, chatKey);
  }
  async function ensureTabInChatGroup(tabId, chatKey, label) {
    try {
      const tab = await chrome.tabs.get(tabId);
      if (isRestrictedTabUrl(tab.url)) return null;
      tabOwners.set(tabId, chatKey);
      const existingGroupId = chatGroups.get(chatKey);
      if (typeof existingGroupId === "number") {
        try {
          await chrome.tabGroups.get(existingGroupId);
          await chrome.tabs.group({ tabIds: [tabId], groupId: existingGroupId });
          return existingGroupId;
        } catch {
          chatGroups.delete(chatKey);
        }
      }
      const newGroupId = await chrome.tabs.group({
        tabIds: [tabId],
        createProperties: { windowId: tab.windowId }
      });
      const title = `Fufucode \xB7 ${(label || "\u534F\u540C").slice(0, 18)}`;
      await chrome.tabGroups.update(newGroupId, { title, color: "cyan" });
      chatGroups.set(chatKey, newGroupId);
      return newGroupId;
    } catch {
      return null;
    }
  }
  async function getGroupLabelForTab(tabId) {
    try {
      const tab = await chrome.tabs.get(tabId);
      if (tab.groupId && tab.groupId !== chrome.tabGroups.TAB_GROUP_ID_NONE) {
        const grp = await chrome.tabGroups.get(tab.groupId);
        return grp.title || "Fufucode";
      }
    } catch {
    }
    return void 0;
  }
  async function listOpenTabs() {
    const tabs = await chrome.tabs.query({});
    return tabs.filter((t) => typeof t.id === "number").map((t) => ({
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
    const targetUrl = chrome.runtime.getURL("panel.html?mode=fulltab");
    const existing = await chrome.tabs.query({ url: targetUrl });
    if (existing.length > 0 && existing[0].id !== void 0) {
      const tab = await chrome.tabs.update(existing[0].id, { active: true });
      if (tab?.windowId !== void 0) {
        await chrome.windows.update(tab.windowId, { focused: true }).catch(() => {
        });
      }
      return tab;
    }
    return await chrome.tabs.create({ url: targetUrl, active: true });
  }
  chrome.tabs.onRemoved.addListener((tabId) => {
    tabOwners.delete(tabId);
  });

  // src/background/overlay-host.ts
  async function ensureScriptInjected(tabId, files) {
    const tab = await chrome.tabs.get(tabId);
    if (isRestrictedTabUrl(tab.url)) {
      throw new Error(`\u53D7 Chrome \u5B89\u5168\u7B56\u7565\u9650\u5236\uFF0C\u65E0\u6CD5\u5728\u7CFB\u7EDF\u5185\u90E8\u9875\u9762\u64CD\u4F5C\uFF1A${tab.url || "(empty)"}`);
    }
    await chrome.scripting.executeScript({
      target: { tabId },
      files
    });
  }
  async function ensureOverlay(tabId) {
    try {
      const ping = await chrome.tabs.sendMessage(tabId, { t: "overlay:ping" });
      if (ping?.ok) return;
    } catch {
    }
    await ensureScriptInjected(tabId, ["content/overlay.js"]);
  }
  async function showOverlayWorking(tabId, label, groupLabel) {
    try {
      await ensureOverlay(tabId);
      await chrome.tabs.sendMessage(tabId, { t: "overlay:showWorking", label, groupLabel });
    } catch {
    }
  }
  async function hideOverlayWorking(tabId) {
    try {
      await chrome.tabs.sendMessage(tabId, { t: "overlay:hideWorking" });
    } catch {
    }
  }
  async function showOverlayNeedsYou(tabId, label) {
    try {
      await ensureOverlay(tabId);
      await chrome.tabs.sendMessage(tabId, { t: "overlay:needsYou", label });
    } catch {
    }
  }
  async function clearOverlayNeedsYou(tabId) {
    try {
      await chrome.tabs.sendMessage(tabId, { t: "overlay:clearNeedsYou" });
    } catch {
    }
  }
  async function animatePointerClick(tabId, x, y, label) {
    try {
      await ensureOverlay(tabId);
      await chrome.tabs.sendMessage(tabId, { t: "overlay:pointerClick", x, y, label });
    } catch {
    }
  }

  // src/background/capture.ts
  var gifFrames = /* @__PURE__ */ new Map();
  function recordRunScreenshot(sessionKey, dataUrl) {
    const list = gifFrames.get(sessionKey) ?? [];
    list.push(dataUrl);
    if (list.length > 30) list.shift();
    gifFrames.set(sessionKey, list);
  }
  function getRunScreenshots(sessionKey) {
    return [...gifFrames.get(sessionKey) ?? []];
  }
  async function withOverlayHidden(tabId, fn) {
    try {
      await ensureOverlay(tabId);
      await chrome.tabs.sendMessage(tabId, { t: "overlay:conceal" });
    } catch {
    }
    try {
      return await fn();
    } finally {
      await chrome.tabs.sendMessage(tabId, { t: "overlay:reveal" }).catch(() => {
      });
    }
  }
  async function captureVisibleTabPng(tabId) {
    const tab = await chrome.tabs.get(tabId);
    if (tab.windowId === void 0) throw new Error("\u6807\u7B7E\u9875\u7F3A\u5C11\u6240\u5C5E\u7A97\u53E3\u3002");
    return await withOverlayHidden(
      tabId,
      () => chrome.tabs.captureVisibleTab(tab.windowId, { format: "png" })
    );
  }
  async function cropAndAnnotateDataUrl(params) {
    const resp = await fetch(params.sourceDataUrl);
    const blob = await resp.blob();
    const bmp = await createImageBitmap(blob);
    try {
      const dpr = params.rect.dpr && params.rect.dpr > 0 ? params.rect.dpr : 1;
      const sx = Math.max(0, Math.min(bmp.width - 1, Math.round(params.rect.x * dpr)));
      const sy = Math.max(0, Math.min(bmp.height - 1, Math.round(params.rect.y * dpr)));
      const sw = Math.max(1, Math.min(bmp.width - sx, Math.round(params.rect.width * dpr)));
      const sh = Math.max(1, Math.min(bmp.height - sy, Math.round(params.rect.height * dpr)));
      const canvas = new OffscreenCanvas(sw, sh);
      const ctx = canvas.getContext("2d");
      if (!ctx) throw new Error("\u65E0\u6CD5\u521B\u5EFA OffscreenCanvas \u4E0A\u4E0B\u6587\u3002");
      ctx.drawImage(bmp, sx, sy, sw, sh, 0, 0, sw, sh);
      if (params.strokes?.length) {
        ctx.save();
        ctx.lineCap = "round";
        ctx.lineJoin = "round";
        ctx.lineWidth = Math.max(2, 3 * dpr);
        for (const stroke of params.strokes) {
          ctx.strokeStyle = stroke.color || "#4BBCE0";
          if (stroke.kind === "pen" && stroke.points.length > 0) {
            ctx.beginPath();
            stroke.points.forEach((pt, idx) => {
              const px = pt.x * dpr - sx;
              const py = pt.y * dpr - sy;
              if (idx === 0) ctx.moveTo(px, py);
              else ctx.lineTo(px, py);
            });
            ctx.stroke();
          } else if (stroke.kind === "rect" && stroke.points.length >= 2) {
            const [p1, p2] = stroke.points;
            const rx = Math.min(p1.x, p2.x) * dpr - sx;
            const ry = Math.min(p1.y, p2.y) * dpr - sy;
            const rw = Math.abs(p2.x - p1.x) * dpr;
            const rh = Math.abs(p2.y - p1.y) * dpr;
            ctx.strokeRect(rx, ry, rw, rh);
          }
        }
        ctx.restore();
      }
      const outBlob = await canvas.convertToBlob({ type: "image/png" });
      return await blobToDataUrl(outBlob);
    } finally {
      bmp.close?.();
    }
  }
  async function probeMainWorldFramework(tabId, x, y, selector) {
    try {
      const res = await chrome.scripting.executeScript({
        target: { tabId },
        world: "MAIN",
        args: [x, y, selector || ""],
        func: (px, py, sel) => {
          let el = null;
          if (sel) {
            try {
              el = document.querySelector(sel);
            } catch {
              el = null;
            }
          }
          if (!el) el = document.elementFromPoint(px, py);
          if (!el) return { kind: "unknown", componentChain: [] };
          const chain = [];
          let sourceFile;
          let lineNumber;
          const keys = Object.keys(el);
          const fiberKey = keys.find((k) => k.startsWith("__reactFiber$") || k.startsWith("__reactInternalInstance$"));
          if (fiberKey) {
            let fiber = el[fiberKey];
            for (let i = 0; i < 24 && fiber; i++, fiber = fiber.return) {
              const t = fiber.type;
              const name = typeof t === "function" ? t.displayName || t.name : typeof t === "object" && t ? t.displayName || t.render?.name : null;
              if (name && !chain.includes(name)) chain.push(name);
              if (!sourceFile && fiber._debugSource) {
                sourceFile = fiber._debugSource.fileName;
                lineNumber = fiber._debugSource.lineNumber;
              }
            }
            return {
              kind: "react",
              componentName: chain[0],
              componentChain: chain,
              sourceFile,
              lineNumber
            };
          }
          let vueInst = el.__vueParentComponent || el.__vue__;
          if (vueInst) {
            for (let i = 0; i < 16 && vueInst; i++, vueInst = vueInst.parent) {
              const n = vueInst.type?.name || vueInst.type?.__name;
              if (n && !chain.includes(n)) chain.push(n);
              if (!sourceFile && vueInst.type?.__file) sourceFile = vueInst.type.__file;
            }
            return {
              kind: "vue",
              componentName: chain[0],
              componentChain: chain,
              sourceFile,
              lineNumber
            };
          }
          return { kind: "unknown", componentChain: [] };
        }
      });
      return res?.[0]?.result ?? { kind: "unknown", componentChain: [] };
    } catch {
      return { kind: "unknown", componentChain: [] };
    }
  }
  async function runInspectProPick(tabId) {
    await ensureOverlay(tabId);
    const picked = await chrome.tabs.sendMessage(tabId, { t: "overlay:pickElement" });
    if (!picked || picked.cancelled || !picked.rect || !picked.point) {
      return { cancelled: true };
    }
    await ensureScriptInjected(tabId, ["content/inspect-pro.js"]);
    const inspectExec = await chrome.scripting.executeScript({
      target: { tabId },
      args: [{ x: picked.point.x, y: picked.point.y, selector: picked.selector }],
      func: (p) => window.__fufucodeInspectPro?.(p) ?? null
    });
    const base = inspectExec?.[0]?.result;
    if (!base) return { cancelled: true };
    const framework = await probeMainWorldFramework(tabId, picked.point.x, picked.point.y, base.selector);
    const fullShot = await captureVisibleTabPng(tabId);
    const padRect = {
      x: Math.max(0, picked.rect.x - 10),
      y: Math.max(0, picked.rect.y - 10),
      width: picked.rect.width + 20,
      height: picked.rect.height + 20,
      dpr: picked.rect.dpr
    };
    const screenshotDataUrl = await cropAndAnnotateDataUrl({ sourceDataUrl: fullShot, rect: padRect });
    return {
      ...base,
      framework,
      screenshotDataUrl,
      screenshotMimeType: "image/png"
    };
  }
  async function runRegionCapturePick(tabId) {
    await ensureOverlay(tabId);
    const picked = await chrome.tabs.sendMessage(tabId, { t: "overlay:pickRegion" });
    if (!picked || picked.cancelled || !picked.rect) {
      return { cancelled: true };
    }
    const fullShot = await captureVisibleTabPng(tabId);
    const cropped = picked.fullViewport && (!picked.strokes || picked.strokes.length === 0) ? fullShot : await cropAndAnnotateDataUrl({
      sourceDataUrl: fullShot,
      rect: picked.rect,
      strokes: picked.strokes
    });
    return {
      dataUrl: cropped,
      note: picked.note,
      rect: picked.rect
    };
  }
  async function blobToDataUrl(blob) {
    const buf = await blob.arrayBuffer();
    const bytes = new Uint8Array(buf);
    let bin = "";
    const chunk = 32768;
    for (let i = 0; i < bytes.length; i += chunk) {
      bin += String.fromCharCode(...bytes.subarray(i, i + chunk));
    }
    return `data:${blob.type || "image/png"};base64,${btoa(bin)}`;
  }

  // src/background/debugger-host.ts
  var attachedTabs = /* @__PURE__ */ new Set();
  var consoleErrors = /* @__PURE__ */ new Map();
  var networkFailures = /* @__PURE__ */ new Map();
  var downloadResolvers = /* @__PURE__ */ new Map();
  function getTabDiagnostics(tabId) {
    return {
      attached: attachedTabs.has(tabId),
      consoleErrors: [...consoleErrors.get(tabId) ?? []],
      networkFailures: [...networkFailures.get(tabId) ?? []]
    };
  }
  function clearTabDiagnostics(tabId) {
    consoleErrors.delete(tabId);
    networkFailures.delete(tabId);
  }
  async function sweepForeignExtensionIframes(tabId) {
    try {
      const res = await chrome.scripting.executeScript({
        target: { tabId, allFrames: false },
        func: () => {
          let hidden = 0;
          const selfOrigin = location.origin;
          document.querySelectorAll("iframe").forEach((iframe) => {
            const src = iframe.getAttribute("src") || "";
            if (src.startsWith("chrome-extension://") && !src.startsWith(selfOrigin)) {
              iframe.style.setProperty("display", "none", "important");
              iframe.setAttribute("data-fufucode-swept", "1");
              hidden++;
            }
          });
          return hidden;
        }
      });
      return Number(res?.[0]?.result ?? 0);
    } catch {
      return 0;
    }
  }
  async function attachDebuggerWithSweep(tabId) {
    if (attachedTabs.has(tabId)) return;
    const target = { tabId };
    const backoffs = [50, 100, 200, 400];
    for (let attempt = 0; attempt <= backoffs.length; attempt++) {
      try {
        await chrome.debugger.attach(target, "1.3");
        attachedTabs.add(tabId);
        await Promise.allSettled([
          chrome.debugger.sendCommand(target, "Runtime.enable"),
          chrome.debugger.sendCommand(target, "Log.enable"),
          chrome.debugger.sendCommand(target, "Network.enable")
        ]);
        return;
      } catch (err) {
        const msg = err instanceof Error ? err.message : String(err);
        const isForeignExt = msg.includes("chrome-extension://") || msg.includes("different extension");
        if (!isForeignExt || attempt === backoffs.length) {
          throw err;
        }
        await sweepForeignExtensionIframes(tabId);
        await new Promise((r) => setTimeout(r, backoffs[attempt]));
      }
    }
  }
  async function detachDebugger(tabId) {
    if (!attachedTabs.has(tabId)) return;
    attachedTabs.delete(tabId);
    try {
      await chrome.debugger.detach({ tabId });
    } catch {
    }
  }
  async function toggleErrorCapture(tabId) {
    if (attachedTabs.has(tabId)) {
      await detachDebugger(tabId);
      return false;
    }
    await attachDebuggerWithSweep(tabId);
    return true;
  }
  async function evaluateInTabViaDebugger(tabId, expression) {
    await attachDebuggerWithSweep(tabId);
    const res = await chrome.debugger.sendCommand({ tabId }, "Runtime.evaluate", {
      expression,
      awaitPromise: true,
      returnByValue: true
    });
    if (res.exceptionDetails) {
      throw new Error(res.exceptionDetails.text || "Runtime.evaluate \u6267\u884C\u629B\u51FA\u5F02\u5E38");
    }
    return res.result?.value ?? res.result?.description ?? null;
  }
  function pushConsole(tabId, entry) {
    const list = consoleErrors.get(tabId) ?? [];
    list.push(entry);
    if (list.length > 80) list.shift();
    consoleErrors.set(tabId, list);
  }
  function pushNetwork(tabId, entry) {
    const list = networkFailures.get(tabId) ?? [];
    list.push(entry);
    if (list.length > 80) list.shift();
    networkFailures.set(tabId, list);
  }
  function initDebuggerListeners() {
    chrome.debugger.onDetach.addListener((source) => {
      if (typeof source.tabId === "number") attachedTabs.delete(source.tabId);
    });
    chrome.tabs.onRemoved.addListener((tabId) => {
      attachedTabs.delete(tabId);
      clearTabDiagnostics(tabId);
    });
    chrome.debugger.onEvent.addListener((source, method, params) => {
      const tabId = source.tabId;
      if (typeof tabId !== "number" || !attachedTabs.has(tabId)) return;
      const p = params ?? {};
      if (method === "Runtime.exceptionThrown") {
        const ex = p.exceptionDetails;
        const text = redactText(ex?.exception?.description || ex?.text || "Uncaught Exception");
        pushConsole(tabId, {
          level: "exception",
          text,
          url: redactUrl(ex?.url || ""),
          line: typeof ex?.lineNumber === "number" ? ex.lineNumber + 1 : void 0,
          timestamp: (/* @__PURE__ */ new Date()).toISOString()
        });
      } else if (method === "Runtime.consoleAPICalled" && (p.type === "error" || p.type === "assert")) {
        const msg = (p.args || []).map((a) => a?.value ?? a?.description ?? a?.type ?? "").join(" ");
        pushConsole(tabId, {
          level: p.type,
          text: redactText(msg).slice(0, 2e3),
          timestamp: (/* @__PURE__ */ new Date()).toISOString()
        });
      } else if (method === "Log.entryAdded" && p.entry?.level === "error") {
        pushConsole(tabId, {
          level: "log.error",
          text: redactText(String(p.entry.text || "")).slice(0, 2e3),
          url: redactUrl(p.entry.url || ""),
          line: p.entry.lineNumber,
          timestamp: (/* @__PURE__ */ new Date()).toISOString()
        });
      } else if (method === "Network.responseReceived" && p.response?.status >= 400) {
        pushNetwork(tabId, {
          method: "HTTP",
          url: redactUrl(p.response.url || ""),
          status: p.response.status,
          statusText: p.response.statusText,
          mimeType: p.response.mimeType,
          requestHeaders: redactHeaders(p.response.requestHeaders),
          timestamp: (/* @__PURE__ */ new Date()).toISOString()
        });
      } else if (method === "Network.loadingFailed") {
        pushNetwork(tabId, {
          method: "NETWORK",
          url: redactUrl(String(p.requestId || "")),
          status: 0,
          statusText: p.errorText || "Failed",
          timestamp: (/* @__PURE__ */ new Date()).toISOString()
        });
      }
    });
    chrome.downloads.onChanged.addListener((delta) => {
      const waiter = downloadResolvers.get(delta.id);
      if (!waiter) return;
      if (delta.state?.current === "complete") {
        downloadResolvers.delete(delta.id);
        chrome.downloads.search({ id: delta.id }).then((items) => {
          if (items[0]) waiter.resolve(items[0]);
        });
      } else if (delta.state?.current === "interrupted") {
        downloadResolvers.delete(delta.id);
        waiter.reject(new Error(delta.error?.current || "\u4E0B\u8F7D\u4E2D\u65AD"));
      }
    });
  }

  // src/background/teach.ts
  var recording = false;
  var recordingTabId = null;
  var recordedSteps = [];
  var onTeachUpdate = null;
  function setTeachListener(cb) {
    onTeachUpdate = cb;
  }
  function getTeachState() {
    return {
      recording,
      recordingTabId,
      steps: [...recordedSteps]
    };
  }
  async function startTeachRecording(tabId) {
    recordedSteps = [];
    recordingTabId = tabId;
    recording = true;
    await ensureScriptInjected(tabId, ["content/recorder.js"]);
    await chrome.tabs.sendMessage(tabId, { t: "recorder:start" });
    onTeachUpdate?.();
  }
  async function stopTeachRecording() {
    recording = false;
    if (recordingTabId !== null) {
      await chrome.tabs.sendMessage(recordingTabId, { t: "recorder:stop" }).catch(() => {
      });
    }
    recordingTabId = null;
    onTeachUpdate?.();
    return [...recordedSteps];
  }
  function clearTeachRecording() {
    recordedSteps = [];
    onTeachUpdate?.();
  }
  function appendRecordedStep(step) {
    if (!recording) return;
    recordedSteps.push(step);
    if (recordedSteps.length > 200) recordedSteps.shift();
    onTeachUpdate?.();
  }
  function synthesizeShortcutPrompt(steps, narration) {
    const lines = [];
    if (narration.trim()) {
      lines.push("\u4EFB\u52A1\u8BF4\u660E\uFF08\u7528\u6237\u8BED\u97F3/\u6587\u5B57\u65C1\u767D\uFF09\uFF1A", narration.trim(), "");
    }
    lines.push("\u8BF7\u4E25\u683C\u6309\u4EE5\u4E0B\u5F55\u5236\u64CD\u4F5C\u6B65\u9AA4\u5728\u6D4F\u89C8\u5668\u4E2D\u590D\u73B0\u5E76\u5B8C\u6210\u9A8C\u8BC1\uFF1A");
    steps.forEach((s, idx) => {
      const label = s.name ? `"${s.name}"` : "";
      const target = s.selector ? `\`${s.selector}\`` : "";
      if (s.kind === "click") lines.push(`${idx + 1}. \u70B9\u51FB ${s.role || s.tagName || "\u5143\u7D20"} ${label} (${target})`);
      else if (s.kind === "input") lines.push(`${idx + 1}. \u5728 ${label || target} \u8F93\u5165 \`${s.value ?? ""}\``);
      else if (s.kind === "change") lines.push(`${idx + 1}. \u5C06 ${label || target} \u66F4\u6539\u4E3A \`${s.value ?? ""}\``);
      else if (s.kind === "submit") lines.push(`${idx + 1}. \u63D0\u4EA4\u8868\u5355 (${target || s.url})`);
      else if (s.kind === "key") lines.push(`${idx + 1}. \u6309\u952E \`${s.key}\` (${target})`);
      else lines.push(`${idx + 1}. \u6253\u5F00 ${s.url}`);
    });
    return lines.join("\n");
  }
  async function listShortcuts() {
    const data = await chrome.storage.local.get(STORAGE_KEYS.shortcuts);
    return Array.isArray(data[STORAGE_KEYS.shortcuts]) ? data[STORAGE_KEYS.shortcuts] : [];
  }
  async function saveShortcut(workflow) {
    const list = await listShortcuts();
    const next = [workflow, ...list.filter((w) => w.id !== workflow.id)];
    await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next });
    return next;
  }
  async function deleteShortcut(id) {
    const list = await listShortcuts();
    const next = list.filter((w) => w.id !== id);
    await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next });
    return next;
  }

  // src/shared/schedules.ts
  function parseTime(hhmm) {
    const m = /^(\d{1,2}):(\d{2})$/.exec(hhmm.trim());
    if (!m) return { hour: 9, minute: 0 };
    const hour = Math.min(23, Math.max(0, Number(m[1])));
    const minute = Math.min(59, Math.max(0, Number(m[2])));
    return { hour, minute };
  }
  function daysInMonth(year, monthIndex0) {
    return new Date(year, monthIndex0 + 1, 0).getDate();
  }
  function computeNextRunMs(schedule, nowMs = Date.now()) {
    if (!schedule.enabled) return null;
    if (schedule.mode === "once") {
      if (schedule.runAtMs && schedule.runAtMs > nowMs) return schedule.runAtMs;
      const { hour: hour2, minute: minute2 } = parseTime(schedule.time);
      const candidate = new Date(nowMs);
      candidate.setHours(hour2, minute2, 0, 0);
      if (candidate.getTime() <= nowMs) candidate.setDate(candidate.getDate() + 1);
      return candidate.getTime();
    }
    const { hour, minute } = parseTime(schedule.time);
    if (schedule.mode === "daily") {
      const candidate = new Date(nowMs);
      candidate.setHours(hour, minute, 0, 0);
      if (candidate.getTime() <= nowMs) candidate.setDate(candidate.getDate() + 1);
      return candidate.getTime();
    }
    if (schedule.mode === "weekly") {
      const targetDow = Math.min(6, Math.max(0, schedule.dayOfWeek ?? new Date(nowMs).getDay()));
      const candidate = new Date(nowMs);
      candidate.setHours(hour, minute, 0, 0);
      let diff = (targetDow - candidate.getDay() + 7) % 7;
      if (diff === 0 && candidate.getTime() <= nowMs) diff = 7;
      candidate.setDate(candidate.getDate() + diff);
      return candidate.getTime();
    }
    if (schedule.mode === "monthly") {
      const desiredDay = Math.min(31, Math.max(1, schedule.dayOfMonth ?? 1));
      const cur = new Date(nowMs);
      for (let offset = 0; offset < 24; offset++) {
        const y = cur.getFullYear() + Math.floor((cur.getMonth() + offset) / 12);
        const m = (cur.getMonth() + offset) % 12;
        const clampedDay = Math.min(desiredDay, daysInMonth(y, m));
        const candidate = new Date(y, m, clampedDay, hour, minute, 0, 0);
        if (candidate.getTime() > nowMs) return candidate.getTime();
      }
      return null;
    }
    if (schedule.mode === "yearly") {
      const desiredMonth0 = Math.min(11, Math.max(0, (schedule.month ?? 1) - 1));
      const desiredDay = Math.min(31, Math.max(1, schedule.dayOfMonth ?? 1));
      const curYear = new Date(nowMs).getFullYear();
      for (let offset = 0; offset < 5; offset++) {
        const y = curYear + offset;
        const clampedDay = Math.min(desiredDay, daysInMonth(y, desiredMonth0));
        const candidate = new Date(y, desiredMonth0, clampedDay, hour, minute, 0, 0);
        if (candidate.getTime() > nowMs) return candidate.getTime();
      }
      return null;
    }
    return null;
  }

  // src/background/notifications.ts
  var lastNotifAt = 0;
  async function notifyUser(title, message, priority = 1) {
    const now = Date.now();
    if (now - lastNotifAt < 1200 && priority < 2) return;
    lastNotifAt = now;
    try {
      await chrome.notifications.create(`fufucode-${now}-${Math.random().toString(36).slice(2, 6)}`, {
        type: "basic",
        iconUrl: chrome.runtime.getURL("icons/icon-128.png"),
        title,
        message: message.slice(0, 300),
        priority
      });
    } catch {
    }
  }

  // src/background/schedules.ts
  var ALARM_PREFIX = "fufucode:sched:";
  async function syncAllShortcutAlarms() {
    const shortcuts = await listShortcuts();
    const existing = await chrome.alarms.getAll();
    const keep = /* @__PURE__ */ new Set();
    for (const sc of shortcuts) {
      if (!sc.schedule?.enabled) continue;
      const alarmName = `${ALARM_PREFIX}${sc.id}`;
      const nextMs = computeNextRunMs(sc.schedule, Date.now());
      if (!nextMs) continue;
      keep.add(alarmName);
      sc.schedule.nextRunMs = nextMs;
      await saveShortcut(sc);
      await chrome.alarms.create(alarmName, { when: nextMs });
    }
    for (const al of existing) {
      if (al.name.startsWith(ALARM_PREFIX) && !keep.has(al.name)) {
        await chrome.alarms.clear(al.name);
      }
    }
  }
  function initScheduleListener(onTriggerShortcut) {
    chrome.alarms.onAlarm.addListener(async (alarm) => {
      if (!alarm.name.startsWith(ALARM_PREFIX)) return;
      const id = alarm.name.slice(ALARM_PREFIX.length);
      const list = await listShortcuts();
      const sc = list.find((w) => w.id === id);
      if (!sc?.schedule?.enabled) return;
      try {
        await notifyUser("Fufucode \u5B9A\u65F6\u4EFB\u52A1\u89E6\u53D1", `\u6B63\u5728\u6267\u884C /${sc.slash} \xB7 ${sc.title}`, 1);
        await onTriggerShortcut(sc);
        sc.schedule.lastRunMs = Date.now();
        sc.schedule.lastError = void 0;
      } catch (err) {
        sc.schedule.lastError = err instanceof Error ? err.message : String(err);
        await notifyUser("Fufucode \u5B9A\u65F6\u4EFB\u52A1\u5931\u8D25", sc.schedule.lastError, 2);
      }
      if (sc.schedule.mode === "once") {
        sc.schedule.enabled = false;
        sc.schedule.nextRunMs = void 0;
      } else {
        sc.schedule.nextRunMs = computeNextRunMs(sc.schedule, Date.now() + 1e3) ?? void 0;
      }
      await saveShortcut(sc);
      await syncAllShortcutAlarms();
    });
  }

  // src/background/gif.ts
  var offscreenPromise = null;
  async function ensureOffscreenDocument() {
    const existing = await chrome.offscreen.hasDocument();
    if (existing) return;
    if (!offscreenPromise) {
      offscreenPromise = chrome.offscreen.createDocument({
        url: "offscreen.html",
        reasons: [chrome.offscreen.Reason.DOM_SCRAPING],
        justification: "Encode captured tab frames into animated GIF using OffscreenCanvas/gifenc"
      }).finally(() => {
        offscreenPromise = null;
      });
    }
    await offscreenPromise;
  }
  async function encodeFramesToGif(frames, delayMs = 700, maxWidth = 960) {
    if (!frames.length) throw new Error("\u5F53\u524D\u4F1A\u8BDD\u8FD8\u6CA1\u6709\u5F55\u5236\u5230\u4EFB\u4F55\u8FD0\u884C\u622A\u56FE\u3002");
    await ensureOffscreenDocument();
    const res = await chrome.runtime.sendMessage({
      target: "offscreen",
      t: "gif:encode",
      frames,
      delayMs,
      maxWidth
    });
    if (!res?.ok || !res.dataUrl) {
      throw new Error(res?.error || "GIF \u7F16\u7801\u5931\u8D25\u3002");
    }
    return res.dataUrl;
  }

  // src/background/context-menus.ts
  function initContextMenus(onAction) {
    const createMenus = () => {
      chrome.contextMenus.removeAll(() => {
        chrome.contextMenus.create({
          id: "fufucode-send-selection",
          title: "\u53D1\u9001\u9009\u4E2D\u5185\u5BB9\u5230 Fufucode",
          contexts: ["selection"]
        });
        chrome.contextMenus.create({
          id: "fufucode-collect-page",
          title: "\u91C7\u96C6\u5F53\u524D\u6574\u9875 (Markdown) \u5230 Fufucode",
          contexts: ["page"]
        });
        chrome.contextMenus.create({
          id: "fufucode-inspect-pro",
          title: "Inspect Pro \u62FE\u53D6\u5143\u7D20 & \u7EC4\u4EF6",
          contexts: ["page", "selection"]
        });
        chrome.contextMenus.create({
          id: "fufucode-capture-region",
          title: "\u533A\u57DF\u622A\u56FE\u4E0E\u753B\u7B14\u6807\u6CE8",
          contexts: ["page"]
        });
      });
    };
    chrome.runtime.onInstalled.addListener(createMenus);
    chrome.runtime.onStartup.addListener(createMenus);
    chrome.contextMenus.onClicked.addListener((info, tab) => {
      if (!tab || typeof tab.id !== "number" || isRestrictedTabUrl(tab.url)) return;
      void onAction(String(info.menuItemId), tab, info.selectionText);
    });
  }

  // src/background/main.ts
  var nativeRelay = new NativeRelayClient();
  var panelPorts = /* @__PURE__ */ new Set();
  var hostsCache = [];
  var selectedHostId = null;
  var activeSessionId = null;
  var activeProjectPath = null;
  var reverseWs = null;
  var reverseWsHostId = null;
  var longPollAbort = null;
  var sessionWs = null;
  var sessionWsKey = null;
  var sessionLastSeq = /* @__PURE__ */ new Map();
  var pendingConfirmations = /* @__PURE__ */ new Map();
  chrome.sidePanel?.setPanelBehavior?.({ openPanelOnActionClick: true }).catch(() => {
  });
  initDebuggerListeners();
  initContextMenus(handleContextMenu);
  initScheduleListener(handleScheduledWorkflow);
  setTeachListener(() => {
    broadcastToPanels({ t: "teach:state", state: getTeachState() });
  });
  nativeRelay.onStateChanged = (connected, error) => {
    broadcastToPanels({ t: "native:state", connected, error });
    if (!connected) nativeRelay.scheduleReconnect(4e3);
  };
  nativeRelay.onEvent = (ev) => {
    sessionLastSeq.set(ev.sessionId, ev.seq);
    broadcastToPanels({
      t: "relay:frame",
      sessionId: ev.sessionId,
      frame: {
        seq: ev.seq,
        t: ev.eventType,
        payload: ev.payload,
        ts: ev.timestampUtc
      }
    });
  };
  nativeRelay.onReverseCommand = (cmd) => {
    void handleInboundReverseCommand(cmd.action, cmd.arguments ?? {}, async (ok, result, error) => {
      nativeRelay.sendReverseResult(
        cmd.id,
        ok ? result : { ok: false, error: error || "\u6267\u884C\u5931\u8D25" }
      );
    });
  };
  chrome.runtime.onConnect.addListener((port) => {
    if (port.name !== "fufucode-panel") return;
    panelPorts.add(port);
    port.onDisconnect.addListener(() => {
      panelPorts.delete(port);
    });
  });
  chrome.tabs.onActivated.addListener((info) => {
    chrome.tabs.get(info.tabId).then((tab) => {
      broadcastToPanels({
        t: "tab:activeChanged",
        tab: {
          tabId: tab.id,
          title: tab.title || "",
          url: redactUrl(tab.url || ""),
          siteContext: detectDevSiteContext(tab.url)
        }
      });
    }).catch(() => {
    });
  });
  chrome.commands.onCommand.addListener(async (command) => {
    const active = await getCurrentActiveTab();
    if (command === "open-fulltab") {
      await openOrFocusFullTab();
      return;
    }
    if (!active || typeof active.id !== "number") return;
    if (command === "capture-region") {
      try {
        const cap = await runRegionCapturePick(active.id);
        if (!cap.cancelled && cap.dataUrl) {
          broadcastToPanels({
            t: "draft:attachment",
            dataUrl: cap.dataUrl,
            note: cap.note || "",
            title: active.title || "",
            url: redactUrl(active.url || "")
          });
        }
      } catch (err) {
        await notifyUser("\u622A\u56FE\u5931\u8D25", err instanceof Error ? err.message : String(err), 2);
      }
    } else if (command === "inspect-element") {
      try {
        const inspect = await runInspectProPick(active.id);
        if (!("cancelled" in inspect)) {
          broadcastToPanels({
            t: "draft:inspect",
            inspect,
            title: active.title || "",
            url: redactUrl(active.url || "")
          });
        }
      } catch (err) {
        await notifyUser("Inspect Pro \u5931\u8D25", err instanceof Error ? err.message : String(err), 2);
      }
    }
  });
  chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
    if (!msg || typeof msg.t !== "string") return false;
    if (msg.target === "offscreen") return false;
    if (msg.t === "overlay:stopRequested") {
      if (activeSessionId) {
        void proxySessionRpc("POST", `/api/sessions/${encodeURIComponent(activeSessionId)}/stop`, "stop", {
          sessionId: activeSessionId
        }).catch(() => {
        });
      }
      sendResponse({ ok: true });
      return false;
    }
    if (msg.t === "recorder:step") {
      appendRecordedStep(msg.step);
      sendResponse({ ok: true });
      return false;
    }
    handlePanelRpc(msg, sender).then((res) => sendResponse(res)).catch((err) => sendResponse({ ok: false, error: err instanceof Error ? err.message : String(err) }));
    return true;
  });
  function broadcastToPanels(payload) {
    for (const port of panelPorts) {
      try {
        port.postMessage(payload);
      } catch {
        panelPorts.delete(port);
      }
    }
  }
  async function getCurrentActiveTab() {
    const [tab] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
    return tab ?? null;
  }
  async function refreshHosts() {
    hostsCache = await discoverAllHosts(nativeRelay);
    if (!selectedHostId || !hostsCache.some((h) => h.id === selectedHostId)) {
      const saved = await chrome.storage.local.get(STORAGE_KEYS.activeTarget);
      const desired = saved[STORAGE_KEYS.activeTarget]?.hostId;
      selectedHostId = hostsCache.find((h) => h.id === desired)?.id ?? hostsCache.find((h) => h.hostType === "app" || h.hostType === "fui")?.id ?? hostsCache[0]?.id ?? null;
    }
    const activeHost = getSelectedHost();
    if (activeHost && activeHost.hostType !== "native") {
      ensureReverseConnection(activeHost);
    } else {
      closeReverseConnections();
    }
    return hostsCache;
  }
  function getSelectedHost() {
    if (!selectedHostId) return hostsCache[0] ?? null;
    return hostsCache.find((h) => h.id === selectedHostId) ?? hostsCache[0] ?? null;
  }
  async function selectHost(hostId) {
    selectedHostId = hostId;
    await chrome.storage.local.set({ [STORAGE_KEYS.activeTarget]: { hostId, sessionId: activeSessionId } });
    const h = getSelectedHost();
    if (h && h.hostType !== "native") {
      ensureReverseConnection(h);
    } else {
      closeReverseConnections();
    }
    closeSessionStream();
    return h;
  }
  function closeReverseConnections() {
    reverseWsHostId = null;
    if (reverseWs) {
      try {
        reverseWs.close();
      } catch {
      }
      reverseWs = null;
    }
    if (longPollAbort) {
      longPollAbort.abort();
      longPollAbort = null;
    }
  }
  function ensureReverseConnection(host) {
    if (host.hostType === "native") return;
    if (reverseWsHostId === host.id && reverseWs && reverseWs.readyState <= WebSocket.OPEN) return;
    closeReverseConnections();
    reverseWsHostId = host.id;
    const wsUrl = toWebSocketUrl(host.url, "/api/reverse-browser");
    const protocols = host.token ? ["fufucode", host.token] : ["fufucode"];
    try {
      const ws = new WebSocket(wsUrl, protocols);
      reverseWs = ws;
      ws.onopen = async () => {
        const tabs = await listOpenTabs().catch(() => []);
        const active = tabs.find((t) => t.active);
        ws.send(
          JSON.stringify({
            t: "handshake",
            clientId: `fufucode-ext-${chrome.runtime.id}`,
            browser: navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome",
            browserVersion: "MV3",
            tabCount: tabs.length,
            activeUrl: active?.url || "",
            capabilities: ["dom", "screenshot", "debugger", "inspect-pro", "tab-groups"]
          })
        );
        broadcastToPanels({ t: "host:reverseState", connected: true, mode: "websocket", hostId: host.id });
      };
      ws.onmessage = (ev) => {
        try {
          const msg = JSON.parse(String(ev.data));
          if (msg.t === "command") {
            void handleInboundReverseCommand(msg.action, msg.arguments ?? {}, async (ok, result, error) => {
              if (ws.readyState === WebSocket.OPEN) {
                ws.send(JSON.stringify({ t: "result", id: msg.id, ok, result, error }));
              } else {
                await callHostHttp(host, "POST", "/api/result", { id: msg.id, ok, result, error }).catch(() => {
                });
              }
            });
          }
        } catch {
        }
      };
      ws.onclose = () => {
        if (reverseWs === ws) {
          reverseWs = null;
          broadcastToPanels({ t: "host:reverseState", connected: false, mode: "disconnected", hostId: host.id });
          if (reverseWsHostId === host.id) {
            startHttpLongPollFallback(host);
          }
        }
      };
    } catch {
      startHttpLongPollFallback(host);
    }
  }
  function startHttpLongPollFallback(host) {
    if (longPollAbort) longPollAbort.abort();
    const ac = new AbortController();
    longPollAbort = ac;
    void (async () => {
      try {
        const tabs = await listOpenTabs().catch(() => []);
        const active = tabs.find((t) => t.active);
        await callHostHttp(host, "POST", "/api/extension/handshake", {
          clientId: `fufucode-ext-${chrome.runtime.id}`,
          browser: "Chrome",
          browserVersion: "MV3",
          tabCount: tabs.length,
          activeUrl: active?.url || "",
          capabilities: ["dom", "screenshot"]
        });
      } catch {
        return;
      }
      while (!ac.signal.aborted && reverseWsHostId === host.id) {
        try {
          const res = await fetch(`${host.url}/api/next`, {
            headers: host.token ? { Authorization: `Bearer ${host.token}` } : {},
            signal: ac.signal
          });
          if (!res.ok) {
            await new Promise((r) => setTimeout(r, 2500));
            continue;
          }
          const text = await res.text();
          if (!text) continue;
          const cmd = JSON.parse(text);
          if (cmd && cmd.id && cmd.action) {
            await handleInboundReverseCommand(cmd.action, cmd.arguments ?? {}, async (ok, result, error) => {
              await callHostHttp(host, "POST", "/api/result", { id: cmd.id, ok, result, error }).catch(() => {
              });
            });
          }
        } catch {
          if (ac.signal.aborted) break;
          await new Promise((r) => setTimeout(r, 2e3));
        }
      }
    })();
  }
  function closeSessionStream() {
    sessionWsKey = null;
    if (sessionWs) {
      try {
        sessionWs.close();
      } catch {
      }
      sessionWs = null;
    }
  }
  function ensureSessionStream(host, sessionId) {
    if (host.hostType === "native") return;
    const key = `${host.id}:${sessionId}`;
    if (sessionWsKey === key && sessionWs && sessionWs.readyState <= WebSocket.OPEN) return;
    closeSessionStream();
    sessionWsKey = key;
    const lastSeq = sessionLastSeq.get(sessionId) ?? 0;
    const url = new URL(toWebSocketUrl(host.url, `/api/sessions/${encodeURIComponent(sessionId)}/events`));
    if (lastSeq > 0) url.searchParams.set("lastSeq", String(lastSeq));
    const protocols = host.token ? ["fufucode", host.token] : ["fufucode"];
    const ws = new WebSocket(url.toString(), protocols);
    sessionWs = ws;
    ws.onmessage = (ev) => {
      try {
        const data = JSON.parse(String(ev.data));
        if (typeof data.seq === "number") sessionLastSeq.set(sessionId, data.seq);
        broadcastToPanels({ t: "relay:frame", sessionId, frame: data });
      } catch {
      }
    };
    ws.onclose = () => {
      if (sessionWs === ws) {
        sessionWs = null;
        setTimeout(() => {
          if (sessionWsKey === key && getSelectedHost()?.id === host.id) {
            ensureSessionStream(host, sessionId);
          }
        }, 2500);
      }
    };
  }
  async function getCustomSensitiveDomains() {
    const data = await chrome.storage.local.get(STORAGE_KEYS.sensitiveDomains);
    return Array.isArray(data[STORAGE_KEYS.sensitiveDomains]) ? data[STORAGE_KEYS.sensitiveDomains] : [];
  }
  async function waitForExtensionConfirmation(params) {
    const confirmId = `ext_conf_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`;
    let domain = "";
    try {
      domain = new URL(params.url).hostname;
    } catch {
      domain = "unknown";
    }
    const request = {
      confirmId,
      tabId: params.tabId,
      url: redactUrl(params.url),
      domain,
      action: params.action,
      reason: params.reason,
      summary: params.summary,
      createdAtMs: Date.now()
    };
    await showOverlayNeedsYou(params.tabId, `\u9700\u8981\u4F60\u5728\u6269\u5C55\u4FA7\u786E\u8BA4\uFF1A${params.action}`);
    await notifyUser("Fufucode \u5B89\u5168\u786E\u8BA4", `${domain}: ${params.reason}`, 2);
    broadcastToPanels({ t: "reverse:confirmRequested", request });
    try {
      return await new Promise((resolve) => {
        const timer = setTimeout(() => {
          pendingConfirmations.delete(confirmId);
          broadcastToPanels({ t: "reverse:confirmClosed", confirmId });
          resolve(false);
        }, 6e4);
        pendingConfirmations.set(confirmId, { request, resolve, timer });
      });
    } finally {
      await clearOverlayNeedsYou(params.tabId);
    }
  }
  async function handleInboundReverseCommand(action, args, reply) {
    try {
      let tab = null;
      if (typeof args.tabId === "number") {
        tab = await chrome.tabs.get(args.tabId).catch(() => null);
      }
      if (!tab) {
        tab = await getCurrentActiveTab();
      }
      if (action === "open_url" || action === "navigate") {
        const rawUrl = String(args.url || "");
        if (!/^https?:\/\//i.test(rawUrl)) {
          await reply(false, null, "\u4EC5\u5141\u8BB8\u5BFC\u822A\u5230 http/https \u5730\u5740\u3002");
          return;
        }
        if (!tab || typeof tab.id !== "number" || isRestrictedTabUrl(tab.url)) {
          tab = await chrome.tabs.create({ url: rawUrl, active: true });
        } else {
          tab = await chrome.tabs.update(tab.id, { url: rawUrl }) ?? tab;
        }
        if (tab && typeof tab.id === "number") {
          await ensureTabInChatGroup(tab.id, activeSessionId || "default", activeSessionId?.slice(0, 8));
        }
        await reply(true, { ok: true, tabId: tab?.id, url: redactUrl(rawUrl) });
        return;
      }
      if (!tab || typeof tab.id !== "number") {
        await reply(false, null, "\u6CA1\u6709\u53EF\u64CD\u4F5C\u7684\u76EE\u6807\u6D4F\u89C8\u5668\u6807\u7B7E\u9875\u3002");
        return;
      }
      const tabId = tab.id;
      if (isRestrictedTabUrl(tab.url)) {
        await reply(false, null, `\u53D7\u4FDD\u62A4\u7CFB\u7EDF\u9875\u9762\u7981\u6B62\u81EA\u52A8\u5316\u63A7\u5236\uFF1A${tab.url}`);
        return;
      }
      const customSensitive = await getCustomSensitiveDomains();
      const riskCheck = requiresExtensionConfirmation({
        action,
        argumentsObj: args,
        url: tab.url,
        selector: typeof args.selector === "string" ? args.selector : void 0,
        targetText: typeof args.targetText === "string" ? args.targetText : void 0,
        customSensitiveDomains: customSensitive
      });
      if (riskCheck.required && args.__confirmed !== true) {
        const approved = await waitForExtensionConfirmation({
          tabId,
          url: tab.url || "",
          action,
          reason: riskCheck.reason,
          summary: `${action} ${JSON.stringify(args).slice(0, 140)}`
        });
        if (!approved) {
          await reply(false, null, `\u6269\u5C55\u4FA7\u5B89\u5168\u95F8\u95E8\u5DF2\u62D2\u7EDD\u64CD\u4F5C\uFF1A${riskCheck.reason}`);
          return;
        }
      }
      await ensureTabInChatGroup(tabId, activeSessionId || "default", "\u534F\u540C");
      const groupLabel = await getGroupLabelForTab(tabId);
      await showOverlayWorking(tabId, `Fufucode \xB7 ${action}`, groupLabel);
      try {
        if (action === "screenshot") {
          const dataUrl = await captureVisibleTabPng(tabId);
          recordRunScreenshot(activeSessionId || "default", dataUrl);
          await reply(true, {
            ok: true,
            url: redactUrl(tab.url || ""),
            title: tab.title || "",
            image: dataUrl
          });
          return;
        }
        if (action === "evaluate") {
          const expr = String(args.script || args.expression || "");
          const value = await evaluateInTabViaDebugger(tabId, expr);
          await reply(true, { ok: true, value });
          return;
        }
        await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
        const resArr = await chrome.scripting.executeScript({
          target: { tabId },
          args: [action, args],
          func: async (act, a) => {
            return await window.__fufucodeDomAgent?.performAction(act, a);
          }
        });
        const res = resArr?.[0]?.result;
        if (res?.point && typeof res.point.x === "number" && typeof res.point.y === "number") {
          await animatePointerClick(tabId, res.point.x, res.point.y, action);
        }
        await reply(Boolean(res?.ok !== false), res ?? { ok: true }, res?.error);
      } finally {
        await hideOverlayWorking(tabId);
      }
    } catch (err) {
      await reply(false, null, err instanceof Error ? err.message : String(err));
    }
  }
  async function proxySessionRpc(method, httpPath, nativeAction, nativeParams = {}, httpBody) {
    await refreshHosts();
    const host = getSelectedHost();
    if (!host) throw new Error("\u5C1A\u672A\u8FDE\u63A5\u4EFB\u4F55 Fufucode \u5BBF\u4E3B\u3002\u8BF7\u542F\u52A8 Fufucode.App / FUI / CLI \u6216\u5728\u8BBE\u7F6E\u4E2D\u6DFB\u52A0\u8FDC\u7A0B\u5BBF\u4E3B\u3002");
    if (host.hostType === "native") {
      return await nativeRelay.request(nativeAction, nativeParams);
    }
    return await callHostHttp(host, method, httpPath, httpBody);
  }
  async function handleContextMenu(menuId, tab, selectionText) {
    if (typeof tab.id !== "number") return;
    try {
      if (menuId === "fufucode-send-selection" && selectionText) {
        await deliverCollect({
          title: tab.title || "\u9009\u4E2D\u6587\u672C",
          url: redactUrl(tab.url || ""),
          kind: "\u7F51\u9875\u5212\u8BCD",
          content: redactText(selectionText)
        });
      } else if (menuId === "fufucode-collect-page") {
        const mdPayload = await collectTabMarkdown(tab.id);
        await deliverCollect({
          title: mdPayload.title,
          url: mdPayload.url,
          kind: "\u6574\u9875 Markdown",
          content: mdPayload.content
        });
      } else if (menuId === "fufucode-inspect-pro") {
        const inspect = await runInspectProPick(tab.id);
        if (!("cancelled" in inspect)) {
          broadcastToPanels({ t: "draft:inspect", inspect, title: tab.title || "", url: redactUrl(tab.url || "") });
        }
      } else if (menuId === "fufucode-capture-region") {
        const cap = await runRegionCapturePick(tab.id);
        if (!cap.cancelled && cap.dataUrl) {
          broadcastToPanels({
            t: "draft:attachment",
            dataUrl: cap.dataUrl,
            note: cap.note || "",
            title: tab.title || "",
            url: redactUrl(tab.url || "")
          });
        }
      }
    } catch (err) {
      await notifyUser("\u53F3\u952E\u91C7\u96C6\u5931\u8D25", err instanceof Error ? err.message : String(err), 2);
    }
  }
  async function collectTabMarkdown(tabId) {
    await ensureScriptInjected(tabId, ["content/collector.js"]);
    const res = await chrome.scripting.executeScript({
      target: { tabId },
      func: () => window.__fufucodeCollect?.() ?? null
    });
    const col = res?.[0]?.result;
    if (!col) throw new Error("\u9875\u9762\u6B63\u6587\u91C7\u96C6\u5931\u8D25\u3002");
    const sections = [];
    if (col.devErrors.length) {
      sections.push("## \u68C0\u6D4B\u5230\u7684\u672C\u5730\u5F00\u53D1\u9519\u8BEF\u906E\u7F69", ...col.devErrors);
    }
    if (col.selection) {
      sections.push("## \u5F53\u524D\u9009\u4E2D\u6587\u672C", col.selection);
    }
    if (col.markdown) {
      sections.push("## \u6B63\u6587\u63D0\u7EAF (Markdown)", col.markdown);
    }
    return {
      title: col.title,
      url: col.url,
      content: sections.join("\n\n"),
      devErrors: col.devErrors
    };
  }
  async function deliverCollect(payload) {
    await refreshHosts();
    const host = getSelectedHost();
    if (!host) throw new Error("\u5F53\u524D\u6CA1\u6709\u53EF\u7528 Fufucode \u5BBF\u4E3B\u3002");
    if (host.hostType === "native") {
      broadcastToPanels({ t: "draft:collect", payload });
      return { ok: true, message: "\u5DF2\u53D1\u9001\u5230\u4FA7\u680F\u8349\u7A3F\u3002" };
    }
    return await callHostHttp(host, "POST", "/api/extension/collect", {
      ...payload,
      targetSessionId: activeSessionId || void 0
    });
  }
  async function handleScheduledWorkflow(sc) {
    if (!activeSessionId) {
      throw new Error("\u672A\u9009\u4E2D\u53EF\u6267\u884C\u5B9A\u65F6\u4EFB\u52A1\u7684\u4F1A\u8BDD\uFF0C\u8BF7\u5728\u4FA7\u680F\u4E2D\u81F3\u5C11\u6253\u5F00\u4E00\u4E2A\u4F1A\u8BDD\u3002");
    }
    const activeTab = await getCurrentActiveTab();
    const prefix = activeTab ? `<chrome-tab id="${activeTab.id}" title="${activeTab.title || ""}" url="${redactUrl(activeTab.url || "")}" />

` : "";
    await proxySessionRpc(
      "POST",
      `/api/sessions/${encodeURIComponent(activeSessionId)}/prompt`,
      "prompt",
      { sessionId: activeSessionId, text: prefix + sc.prompt },
      { text: prefix + sc.prompt }
    );
  }
  async function handlePanelRpc(msg, _sender) {
    switch (msg.t) {
      case "panel:init": {
        const hosts = await refreshHosts();
        const [tabs, activeTab, shortcuts, customSensitive] = await Promise.all([
          listOpenTabs(),
          getCurrentActiveTab(),
          listShortcuts(),
          getCustomSensitiveDomains()
        ]);
        const host = getSelectedHost();
        if (host && host.hostType !== "native" && activeSessionId) {
          ensureSessionStream(host, activeSessionId);
        }
        return {
          ok: true,
          hosts,
          selectedHostId: host?.id ?? null,
          activeSessionId,
          activeProjectPath,
          nativeConnected: nativeRelay.isConnected,
          nativeError: nativeRelay.error,
          tabs,
          activeTab: activeTab ? {
            tabId: activeTab.id,
            title: activeTab.title || "",
            url: redactUrl(activeTab.url || ""),
            siteContext: detectDevSiteContext(activeTab.url)
          } : null,
          teachState: getTeachState(),
          shortcuts,
          customSensitiveDomains: customSensitive,
          pendingConfirmations: Array.from(pendingConfirmations.values()).map((x) => x.request)
        };
      }
      case "hosts:refresh":
        return { ok: true, hosts: await refreshHosts(), selectedHostId: getSelectedHost()?.id ?? null };
      case "hosts:select": {
        const h = await selectHost(String(msg.hostId || ""));
        return { ok: true, host: h };
      }
      case "hosts:pairRemote": {
        const url = String(msg.url || "").trim().replace(/\/+$/, "");
        const code = String(msg.code || "").trim();
        const label = String(msg.label || url).trim();
        const paired = await pairHostWithCode({ url, code, label });
        if (!paired.ok || !paired.token) return { ok: false, error: paired.error || "\u914D\u5BF9\u5931\u8D25" };
        const list = await loadRemoteProfiles();
        const profile = {
          id: `remote:${paired.deviceId || Date.now()}`,
          label,
          url,
          token: paired.token,
          deviceId: paired.deviceId,
          createdAtUtc: (/* @__PURE__ */ new Date()).toISOString()
        };
        await saveRemoteProfiles([profile, ...list.filter((x) => x.url !== url)]);
        await refreshHosts();
        await selectHost(profile.id);
        return { ok: true, profile };
      }
      case "hosts:removeRemote": {
        const list = await loadRemoteProfiles();
        await saveRemoteProfiles(list.filter((x) => x.id !== msg.id));
        await refreshHosts();
        return { ok: true };
      }
      case "session:workspaceTree":
        return { ok: true, tree: await proxySessionRpc("GET", "/api/workspace/tree", "workspaceTree") };
      case "session:registerProject":
        return {
          ok: true,
          project: await proxySessionRpc("POST", "/api/projects", "registerProject", { path: msg.path }, { path: msg.path })
        };
      case "session:create": {
        const snap = await proxySessionRpc(
          "POST",
          "/api/sessions",
          "createSession",
          { project: msg.project, backend: msg.backend, name: msg.name },
          { project: msg.project, backend: msg.backend, name: msg.name }
        );
        const sid = snap?.session?.id;
        if (sid) {
          activeSessionId = sid;
          activeProjectPath = snap?.session?.projectPath ?? null;
          const h = getSelectedHost();
          if (h && h.hostType !== "native") ensureSessionStream(h, sid);
        }
        return { ok: true, snapshot: snap };
      }
      case "session:open": {
        const sid = String(msg.sessionId || "");
        const snap = await proxySessionRpc(
          "GET",
          `/api/sessions/${encodeURIComponent(sid)}/snapshot`,
          "openSession",
          { sessionId: sid }
        );
        activeSessionId = sid;
        activeProjectPath = snap?.session?.projectPath ?? null;
        await chrome.storage.local.set({ [STORAGE_KEYS.activeTarget]: { hostId: selectedHostId, sessionId: sid } });
        const h = getSelectedHost();
        if (h && h.hostType !== "native") ensureSessionStream(h, sid);
        return { ok: true, snapshot: snap };
      }
      case "session:getEntries":
        return {
          ok: true,
          data: await proxySessionRpc(
            "GET",
            `/api/sessions/${encodeURIComponent(msg.sessionId)}/entries?before=${encodeURIComponent(msg.before || "")}&limit=${msg.limit || 30}`,
            "getEntries",
            { sessionId: msg.sessionId, before: msg.before, limit: msg.limit || 30 }
          )
        };
      case "session:patch":
        return {
          ok: true,
          snapshot: await proxySessionRpc(
            "PATCH",
            `/api/sessions/${encodeURIComponent(msg.sessionId)}`,
            "patchSession",
            { sessionId: msg.sessionId, name: msg.name, archived: msg.archived },
            { name: msg.name, archived: msg.archived }
          )
        };
      case "session:fork":
        return {
          ok: true,
          snapshot: await proxySessionRpc(
            "POST",
            `/api/sessions/${encodeURIComponent(msg.sessionId)}/fork`,
            "forkSession",
            { sessionId: msg.sessionId, entryId: msg.entryId },
            { entryId: msg.entryId }
          )
        };
      case "session:delete":
        await proxySessionRpc(
          "DELETE",
          `/api/sessions/${encodeURIComponent(msg.sessionId)}`,
          "deleteSession",
          { sessionId: msg.sessionId }
        );
        if (activeSessionId === msg.sessionId) activeSessionId = null;
        return { ok: true };
      case "session:prompt": {
        const sid = String(msg.sessionId || activeSessionId || "");
        return await proxySessionRpc(
          "POST",
          `/api/sessions/${encodeURIComponent(sid)}/${msg.steer ? "steer" : "prompt"}`,
          msg.steer ? "steer" : "prompt",
          { sessionId: sid, text: msg.text, steer: Boolean(msg.steer), followUp: Boolean(msg.followUp), images: msg.images },
          { text: msg.text, steer: Boolean(msg.steer), followUp: Boolean(msg.followUp), images: msg.images }
        );
      }
      case "session:stop":
        return await proxySessionRpc(
          "POST",
          `/api/sessions/${encodeURIComponent(msg.sessionId)}/stop`,
          "stop",
          { sessionId: msg.sessionId }
        );
      case "session:dequeueLast":
        return await proxySessionRpc(
          "DELETE",
          `/api/sessions/${encodeURIComponent(msg.sessionId)}/queue/last`,
          "dequeueLast",
          { sessionId: msg.sessionId }
        );
      case "session:getModels":
        return {
          ok: true,
          data: await proxySessionRpc(
            "GET",
            `/api/models?sessionId=${encodeURIComponent(msg.sessionId || "")}`,
            "getModels",
            { sessionId: msg.sessionId }
          )
        };
      case "session:setModel":
        return {
          ok: true,
          snapshot: await proxySessionRpc(
            "POST",
            `/api/sessions/${encodeURIComponent(msg.sessionId)}/model`,
            "setModel",
            { sessionId: msg.sessionId, provider: msg.provider, modelId: msg.modelId },
            { provider: msg.provider, modelId: msg.modelId }
          )
        };
      case "session:setThinking":
        return {
          ok: true,
          snapshot: await proxySessionRpc(
            "POST",
            `/api/sessions/${encodeURIComponent(msg.sessionId)}/thinking`,
            "setThinking",
            { sessionId: msg.sessionId, level: msg.level },
            { level: msg.level }
          )
        };
      case "session:setMode":
        return {
          ok: true,
          snapshot: await proxySessionRpc(
            "POST",
            `/api/sessions/${encodeURIComponent(msg.sessionId)}/mode`,
            "setMode",
            { sessionId: msg.sessionId, mode: msg.mode },
            { mode: msg.mode }
          )
        };
      case "session:compact":
        return await proxySessionRpc(
          "POST",
          `/api/sessions/${encodeURIComponent(msg.sessionId)}/compact`,
          "compact",
          { sessionId: msg.sessionId, force: Boolean(msg.force) },
          { force: Boolean(msg.force) }
        );
      case "session:uiResponse":
        return await proxySessionRpc(
          "POST",
          `/api/sessions/${encodeURIComponent(msg.sessionId)}/ui-response`,
          "uiResponse",
          {
            sessionId: msg.sessionId,
            requestId: msg.requestId,
            decision: msg.decision,
            value: msg.value,
            cancelled: Boolean(msg.cancelled)
          },
          {
            requestId: msg.requestId,
            decision: msg.decision,
            value: msg.value,
            cancelled: Boolean(msg.cancelled)
          }
        );
      case "git:changes":
        return {
          ok: true,
          data: await proxySessionRpc(
            "GET",
            `/api/git/changes?project=${encodeURIComponent(msg.project || "")}`,
            "gitChanges",
            { project: msg.project }
          )
        };
      case "git:diff":
        return {
          ok: true,
          data: await proxySessionRpc(
            "GET",
            `/api/git/diff?project=${encodeURIComponent(msg.project || "")}&file=${encodeURIComponent(msg.file || "")}`,
            "gitDiff",
            { project: msg.project, file: msg.file }
          )
        };
      case "tab:list":
        return { ok: true, tabs: await listOpenTabs() };
      case "tab:takeOver": {
        const chatKey = String(msg.chatKey || activeSessionId || "default");
        setTabOwner(msg.tabId, chatKey);
        await ensureTabInChatGroup(msg.tabId, chatKey, msg.label);
        return { ok: true, tabs: await listOpenTabs() };
      }
      case "tab:inspectPro": {
        const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
        if (!tab?.id) throw new Error("\u672A\u627E\u5230\u53EF\u7528\u6807\u7B7E\u9875\u3002");
        const inspect = await runInspectProPick(tab.id);
        return { ok: true, inspect };
      }
      case "tab:captureRegion": {
        const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
        if (!tab?.id) throw new Error("\u672A\u627E\u5230\u53EF\u7528\u6807\u7B7E\u9875\u3002");
        const cap = await runRegionCapturePick(tab.id);
        return { ok: true, capture: cap };
      }
      case "tab:collectMarkdown": {
        const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
        if (!tab?.id) throw new Error("\u672A\u627E\u5230\u53EF\u7528\u6807\u7B7E\u9875\u3002");
        return { ok: true, collected: await collectTabMarkdown(tab.id) };
      }
      case "debugger:toggleErrorCapture": {
        const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
        if (!tab?.id) throw new Error("\u672A\u627E\u5230\u76EE\u6807\u6807\u7B7E\u9875\u3002");
        const attached = await toggleErrorCapture(tab.id);
        return { ok: true, attached, diagnostics: getTabDiagnostics(tab.id) };
      }
      case "debugger:getDiagnostics": {
        const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
        if (!tab?.id) return { ok: true, diagnostics: { attached: false, consoleErrors: [], networkFailures: [] } };
        return { ok: true, diagnostics: getTabDiagnostics(tab.id) };
      }
      case "debugger:detach": {
        if (msg.tabId) await detachDebugger(msg.tabId);
        return { ok: true };
      }
      case "panel:collect":
        return await deliverCollect({
          title: msg.title || "\u7F51\u9875\u5F15\u7528",
          url: msg.url || "",
          kind: msg.kind,
          selector: msg.selector,
          content: msg.content || "",
          images: msg.images
        });
      case "teach:start": {
        const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
        if (!tab?.id) throw new Error("\u8BF7\u5148\u6253\u5F00\u8981\u5F55\u5236\u7684\u7F51\u9875\u6807\u7B7E\u9875\u3002");
        await startTeachRecording(tab.id);
        return { ok: true, state: getTeachState() };
      }
      case "teach:stop": {
        const steps = await stopTeachRecording();
        return { ok: true, steps, state: getTeachState() };
      }
      case "teach:clear":
        clearTeachRecording();
        return { ok: true, state: getTeachState() };
      case "teach:saveShortcut": {
        const workflow = {
          id: msg.id || `sc_${Date.now().toString(36)}`,
          slash: String(msg.slash || "workflow").replace(/^\/+/, ""),
          title: String(msg.title || "\u81EA\u5B9A\u4E49\u5DE5\u4F5C\u6D41"),
          domain: String(msg.domain || "*"),
          prompt: msg.prompt || synthesizeShortcutPrompt(msg.steps || [], msg.narration || ""),
          steps: msg.steps,
          narration: msg.narration,
          schedule: msg.schedule,
          createdAtMs: msg.createdAtMs || Date.now(),
          updatedAtMs: Date.now()
        };
        const shortcuts = await saveShortcut(workflow);
        await syncAllShortcutAlarms();
        return { ok: true, shortcuts };
      }
      case "teach:deleteShortcut": {
        const shortcuts = await deleteShortcut(String(msg.id || ""));
        await syncAllShortcutAlarms();
        return { ok: true, shortcuts };
      }
      case "gif:export": {
        const frames = getRunScreenshots(String(msg.sessionKey || activeSessionId || "default"));
        const dataUrl = await encodeFramesToGif(frames, msg.delayMs ?? 700, msg.maxWidth ?? 960);
        return { ok: true, dataUrl, frameCount: frames.length };
      }
      case "reverse:decideConfirm": {
        const pending = pendingConfirmations.get(String(msg.confirmId || ""));
        if (!pending) return { ok: false, error: "\u786E\u8BA4\u8BF7\u6C42\u5DF2\u8D85\u65F6\u6216\u4E0D\u5B58\u5728" };
        clearTimeout(pending.timer);
        pendingConfirmations.delete(msg.confirmId);
        broadcastToPanels({ t: "reverse:confirmClosed", confirmId: msg.confirmId });
        pending.resolve(Boolean(msg.approved));
        return { ok: true };
      }
      case "settings:setSensitiveDomains": {
        const patterns = Array.isArray(msg.patterns) ? msg.patterns.map(String) : [];
        await chrome.storage.local.set({ [STORAGE_KEYS.sensitiveDomains]: patterns });
        return { ok: true, patterns };
      }
      case "ui:openFullTab":
        await openOrFocusFullTab();
        return { ok: true };
      case "ui:openOptions":
        await chrome.runtime.openOptionsPage();
        return { ok: true };
      default:
        return { ok: false, error: `\u672A\u77E5\u540E\u53F0\u6307\u4EE4\uFF1A${msg.t}` };
    }
  }
  void syncAllShortcutAlarms();
  void refreshHosts();
})();
