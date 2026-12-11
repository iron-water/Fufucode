import { useCallback, useEffect, useMemo, useRef, useState } from "preact/hooks";
import { createRpcProxy } from "../shared/rpc";
import { DEFAULT_SENSITIVE_DOMAIN_PATTERNS } from "../shared/constants";
import { computeNextRunMs, formatScheduleSummary } from "../shared/schedules";
import { redactHeaders, redactText, redactUrl } from "../shared/redaction";
import type { BackgroundRpc } from "../background/main";
import type { DiagnosticNetworkFailure, GitChangeFileDto, GitDiffHunkDto, InspectProResult, RecordedStep, RelayHostEndpoint, ScheduleConfig, ShortcutWorkflow } from "../shared/protocol";

const rpc = createRpcProxy<BackgroundRpc>();

export function GitDiffPane({ projectPath }: { projectPath: string | null }) {
  const [files, setFiles] = useState<GitChangeFileDto[]>([]);
  const [selected, setSelected] = useState<string | null>(null);
  const [hunks, setHunks] = useState<GitDiffHunkDto[]>([]);
  const [err, setErr] = useState<string | null>(null);

  const load = useCallback(async () => {
    if (!projectPath) return;
    setErr(null);
    try {
      const d = (await rpc.gitChanges(projectPath)) as { files?: GitChangeFileDto[]; error?: string };
      setFiles(d?.files ?? []); if (d?.error) setErr(d.error);
    } catch (e) { setErr(e instanceof Error ? e.message : String(e)); }
  }, [projectPath]);

  useEffect(() => { setSelected(null); setHunks([]); void load(); }, [load]);

  return (
    <div style={{ display: "flex", flexDirection: "column", flex: 1, minHeight: 0 }}>
      <div className="topbar" style={{ justifyContent: "space-between" }}>
        <strong>Git 变更 ({files.length})</strong>
        <button className="btn-ghost" onClick={load}>⟳</button>
      </div>
      {err && <div className="banner-warn" style={{ margin: 8 }}>{err}</div>}
      <div className="scroll-y" style={{ display: "flex", flexDirection: "column", gap: 5 }}>
        {!projectPath ? <span style={{ color: "var(--muted)" }}>打开会话后查看工作区变更</span> : files.map((f) => (
          <button key={f.path} className={`btn-ghost ${selected === f.path ? "active" : ""}`} style={{ justifyContent: "space-between", width: "100%" }}
            onClick={async () => {
              setSelected(f.path);
              const d = (await rpc.gitDiff(projectPath, f.path)) as { hunks?: GitDiffHunkDto[]; error?: string };
              setHunks(d?.hunks ?? []); if (d?.error) setErr(d.error);
            }}>
            <span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{f.path}</span>
            <span style={{ fontSize: 11 }}><span style={{ color: "#34d399" }}>+{f.addedLines}</span> <span style={{ color: "#ef4444" }}>-{f.removedLines}</span></span>
          </button>
        ))}
        {selected && hunks.length > 0 && (
          <div className="card-box" style={{ padding: 0, overflow: "hidden", marginTop: 4 }}>
            <div style={{ padding: "4px 8px", borderBottom: "1px solid var(--border)", fontSize: 11.5, fontWeight: 600 }}>{selected}</div>
            <div style={{ maxHeight: 340, overflow: "auto", fontFamily: "Consolas,monospace", fontSize: 11.5 }}>
              {hunks.map((h, i) => (
                <div key={i}>
                  <div style={{ padding: "2px 8px", background: "var(--surface)", color: "var(--accent)" }}>{h.header}</div>
                  {h.lines.map((l, j) => <div key={j} className={l.kind === "Add" ? "diff-add" : l.kind === "Remove" ? "diff-rem" : "diff-ctx"} style={{ padding: "1px 8px", whiteSpace: "pre" }}>{l.kind === "Add" ? "+" : l.kind === "Remove" ? "-" : " "} {l.text}</div>)}
                </div>
              ))}
            </div>
          </div>
        )}
      </div>
    </div>
  );
}

export function InspectPane({ inspect, onInject, onCopy }: { inspect: InspectProResult | null; onInject: (r: InspectProResult) => void; onCopy: (s: string) => void }) {
  if (!inspect) return <div style={{ padding: 14, color: "var(--muted)" }}>点击“拾取”或按 Ctrl+Shift+X 查看盒模型、ARIA 与 React/Vue 源码线索。</div>;
  return (
    <div className="scroll-y" style={{ display: "flex", flexDirection: "column", gap: 8 }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
        <strong>Inspect Pro · &lt;{inspect.tagName}&gt;</strong>
        <button className="btn-primary" onClick={() => onInject(inspect)}>送入草稿</button>
      </div>
      {inspect.screenshotDataUrl && <img src={inspect.screenshotDataUrl} alt="el" style={{ maxWidth: "100%", borderRadius: 6, border: "1px solid var(--border)" }} />}
      <div className="card-box">
        <div style={{ display: "flex", justifyContent: "space-between" }}><b>CSS 选择器</b><button className="btn-ghost" onClick={() => onCopy(inspect.selector)}>复制</button></div>
        <pre className="code-block">{inspect.selector}</pre>
        <div style={{ display: "flex", justifyContent: "space-between" }}><b>Playwright</b><button className="btn-ghost" onClick={() => onCopy(inspect.playwrightSelector)}>复制</button></div>
        <pre className="code-block">{inspect.playwrightSelector}</pre>
      </div>
      {inspect.framework.kind !== "unknown" && (
        <div className="card-box">
          <b>{inspect.framework.kind.toUpperCase()} · {inspect.framework.componentName || "组件"}</b>
          {inspect.framework.sourceFile && <div>源码：<code>{inspect.framework.sourceFile}:{inspect.framework.lineNumber ?? 1}</code></div>}
          {inspect.framework.componentChain.length > 0 && <div style={{ color: "var(--muted)", marginTop: 3 }}>{inspect.framework.componentChain.slice(0, 6).join(" ← ")}</div>}
        </div>
      )}
      <div className="card-box" style={{ fontSize: 12, display: "flex", flexDirection: "column", gap: 3 }}>
        <div>尺寸：{inspect.rect.width}×{inspect.rect.height} (DPR {inspect.rect.dpr}) · 内容 {inspect.boxModel.content.width}×{inspect.boxModel.content.height}</div>
        <div>盒模型：Margin {inspect.boxModel.margin.join("/")} · Border {inspect.boxModel.border.join("/")} · Padding {inspect.boxModel.padding.join("/")}</div>
        {inspect.flexGrid && <div>布局：{inspect.flexGrid.display}{inspect.flexGrid.flexDirection ? ` (${inspect.flexGrid.flexDirection})` : ""}{inspect.flexGrid.gap && inspect.flexGrid.gap !== "normal" ? ` · gap ${inspect.flexGrid.gap}` : ""}{inspect.flexGrid.gridTemplateColumns ? ` · cols ${inspect.flexGrid.gridTemplateColumns}` : ""}</div>}
        <div>字体：{inspect.computedStyle.fontSize} · {inspect.computedStyle.color} · ARIA: {inspect.aria.role || "-"} "{inspect.aria.name}"</div>
      </div>
    </div>
  );
}

export function TeachModal({ open, recording, steps, activeUrl, onSave, onClose }: {
  open: boolean; recording: boolean; steps: RecordedStep[]; activeUrl: string;
  onSave: (s: Partial<ShortcutWorkflow>) => Promise<void>; onClose: () => void;
}) {
  const [slash, setSlash] = useState("check-flow");
  const [title, setTitle] = useState("网页工作流");
  const [narration, setNarration] = useState("");
  const [listening, setListening] = useState(false);
  const [schedEnabled, setSchedEnabled] = useState(false);
  const [mode, setMode] = useState<ScheduleConfig["mode"]>("daily");
  const [time, setTime] = useState("09:00");
  const [dow, setDow] = useState(1);
  const [dom, setDom] = useState(1);
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const recRef = useRef<any>(null);

  const sched = useMemo<ScheduleConfig | undefined>(() => {
    if (!schedEnabled) return undefined;
    const base: ScheduleConfig = { id: "s", enabled: true, mode, time, dayOfWeek: dow, dayOfMonth: dom };
    base.nextRunMs = computeNextRunMs(base) ?? undefined;
    return base;
  }, [schedEnabled, mode, time, dow, dom]);

  if (!open) return null;
  const toggleVoice = () => {
    if (listening) { recRef.current?.stop(); return setListening(false); }
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const SR = (window as any).SpeechRecognition || (window as any).webkitSpeechRecognition;
    if (!SR) return setNarration((p) => (p ? p + "\n" : "") + "[未检测到 Web Speech 识别，可直接输入说明]");
    const rec = new SR(); rec.lang = "zh-CN"; rec.continuous = true;
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    rec.onresult = (e: any) => { const txt = [...e.results].slice(e.resultIndex).filter((r: any) => r.isFinal).map((r: any) => r[0].transcript).join(" "); if (txt) setNarration((p) => (p ? p + " " : "") + txt); };
    rec.onend = rec.onerror = () => setListening(false);
    recRef.current = rec; setListening(true); rec.start();
  };
  const domain = (() => { try { return new URL(activeUrl).hostname; } catch { return "*"; } })();

  return (
    <div className="modal-mask"><div className="modal-card">
      <div style={{ display: "flex", justifyContent: "space-between" }}><strong>Teach 录制与定时工作流</strong><button className="btn-ghost" onClick={onClose}>✕</button></div>
      <div className="chip-row">
        {!recording ? <button className="btn-primary" onClick={() => void rpc.startTeach()}>开始录制</button> : <button className="btn-danger" onClick={() => void rpc.stopTeach()}>停止录制</button>}
        <button className="btn-ghost" onClick={() => void rpc.clearTeach()} disabled={!steps.length}>清空 ({steps.length})</button>
        <button className={`btn-ghost ${listening ? "active" : ""}`} onClick={toggleVoice}>{listening ? "停止语音" : "语音旁白"}</button>
      </div>
      <div style={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: 6 }}>
        <input className="input" value={slash} onInput={(e) => setSlash((e.target as HTMLInputElement).value)} placeholder="slash 命令" />
        <input className="input" value={title} onInput={(e) => setTitle((e.target as HTMLInputElement).value)} placeholder="标题" />
      </div>
      <textarea className="textarea" rows={3} value={narration} onInput={(e) => setNarration((e.target as HTMLTextAreaElement).value)} placeholder="可选旁白说明…" />
      {steps.length > 0 && <div className="card-box" style={{ maxHeight: 110, overflowY: "auto", fontSize: 11.5 }}>{steps.map((s, i) => <div key={i}>{i + 1}. {s.kind} · {s.name || s.selector}</div>)}</div>}
      <div className="card-box">
        <label style={{ display: "flex", gap: 6, alignItems: "center" }}><input type="checkbox" checked={schedEnabled} onChange={(e) => setSchedEnabled((e.target as HTMLInputElement).checked)} /><b>Chrome Alarms 定时执行</b></label>
        {schedEnabled && (
          <div className="chip-row" style={{ marginTop: 6 }}>
            <select className="select" value={mode} onChange={(e) => setMode((e.target as HTMLSelectElement).value as ScheduleConfig["mode"])}>
              <option value="once">单次</option><option value="daily">每天</option><option value="weekly">每周</option><option value="monthly">每月</option><option value="yearly">每年</option>
            </select>
            <input className="input" type="time" value={time} onChange={(e) => setTime((e.target as HTMLInputElement).value)} />
            {mode === "weekly" && <select className="select" value={dow} onChange={(e) => setDow(+(e.target as HTMLSelectElement).value)}>{["日", "一", "二", "三", "四", "五", "六"].map((n, i) => <option key={i} value={i}>周{n}</option>)}</select>}
            {(mode === "monthly" || mode === "yearly") && <input className="input" type="number" min={1} max={31} style={{ width: 60 }} value={dom} onChange={(e) => setDom(+(e.target as HTMLInputElement).value)} />}
            {sched && <span style={{ color: "var(--muted)", fontSize: 11.5 }}>{formatScheduleSummary(sched)}</span>}
          </div>
        )}
      </div>
      <div style={{ display: "flex", justifyContent: "flex-end", gap: 8 }}>
        <button className="btn-ghost" onClick={onClose}>关闭</button>
        <button className="btn-primary" disabled={!slash.trim()} onClick={async () => { await onSave({ slash, title, domain, steps, narration, schedule: sched }); onClose(); }}>保存</button>
      </div>
    </div></div>
  );
}

export function SettingsModal({ open, hosts, nativeConnected, nativeError, sensitiveDomains, onReload, onClose }: {
  open: boolean; hosts: RelayHostEndpoint[]; nativeConnected: boolean; nativeError: string | null; sensitiveDomains: string[];
  onReload: () => Promise<void>; onClose: () => void;
}) {
  const [url, setUrl] = useState("http://127.0.0.1:54321"), [code, setCode] = useState(""), [label, setLabel] = useState("远程主机"), [msg, setMsg] = useState("");
  const [domTxt, setDomTxt] = useState(sensitiveDomains.join("\n"));
  if (!open) return null;
  const remoteHosts = hosts.filter((h) => h.hostType === "remote");

  return (
    <div className="modal-mask"><div className="modal-card">
      <div style={{ display: "flex", justifyContent: "space-between" }}><strong>连接配对、安全域名与 Native Host</strong><button className="btn-ghost" onClick={onClose}>✕</button></div>
      <div className="card-box" style={{ fontSize: 12 }}>
        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
          <b>Native Messaging：{nativeConnected ? "已连接 (免 PIN)" : "未连接"}</b>
          <button className="btn-ghost" onClick={() => { void navigator.clipboard.writeText(`fufucode browser-relay install --id ${chrome.runtime.id}`); setMsg("已复制安装命令"); }}>复制安装命令</button>
        </div>
        {!nativeConnected && nativeError && <div style={{ color: "var(--muted)", marginTop: 4 }}>{nativeError}</div>}
      </div>
      <div className="card-box" style={{ display: "flex", flexDirection: "column", gap: 6 }}>
        <b>添加局域网 / 本机配对 (6 位码或 4 位 PIN)</b>
        <input className="input" value={url} onInput={(e) => setUrl((e.target as HTMLInputElement).value)} placeholder="http://127.0.0.1:54321" />
        <div style={{ display: "grid", gridTemplateColumns: "1fr 120px", gap: 6 }}>
          <input className="input" value={label} onInput={(e) => setLabel((e.target as HTMLInputElement).value)} placeholder="备注" />
          <input className="input" value={code} onInput={(e) => setCode((e.target as HTMLInputElement).value)} placeholder="配对码/PIN" />
        </div>
        {msg && <div className="banner-info">{msg}</div>}
        <button className="btn-primary" style={{ alignSelf: "flex-end" }} disabled={!url.trim() || !code.trim()}
          onClick={async () => { const r = await rpc.pairRemote(url, code, label); setMsg(r.ok ? "配对成功" : r.error || "失败"); if (r.ok) { setCode(""); await onReload(); } }}>配对</button>
      </div>
      {remoteHosts.length > 0 && <div className="card-box">{remoteHosts.map((h) => <div key={h.id} style={{ display: "flex", justifyContent: "space-between", marginBottom: 4 }}><span>{h.label} ({h.url})</span><button className="btn-danger" onClick={async () => { await rpc.removeRemote(h.id); await onReload(); }}>移除</button></div>)}</div>}
      <div className="card-box" style={{ display: "flex", flexDirection: "column", gap: 6 }}>
        <b>自定义敏感域名规则 (内置: {DEFAULT_SENSITIVE_DOMAIN_PATTERNS.slice(0, 4).join(", ")})</b>
        <textarea className="textarea" rows={3} value={domTxt} onInput={(e) => setDomTxt((e.target as HTMLTextAreaElement).value)} placeholder="每行一个域名通配符…" />
        <button className="btn-primary" style={{ alignSelf: "flex-end" }} onClick={async () => { await rpc.setSensitiveDomains(domTxt.split(/\r?\n/).map((x) => x.trim()).filter(Boolean)); setMsg("已保存安全域名规则"); }}>保存规则</button>
      </div>
    </div></div>
  );
}

export function DevToolsView() {
  const tabId = chrome.devtools.inspectedWindow.tabId;
  const [failures, setFailures] = useState<DiagnosticNetworkFailure[]>([]);
  const [nodeInfo, setNodeInfo] = useState<{ selector?: string; componentName?: string; chain?: string[]; sourceFile?: string; lineNumber?: number; devErrors?: string[]; pageUrl?: string }>({});
  const [status, setStatus] = useState("");
  const [capturing, setCapturing] = useState(false);

  const scan = useCallback(() => {
    chrome.devtools.network.getHAR((har) => {
      // eslint-disable-next-line @typescript-eslint/no-explicit-any
      const bad = (har?.entries ?? []).filter((e: any) => (e.response?.status ?? 0) >= 400 || (e.response?.status ?? 0) === 0).map((e: any) => ({
        method: e.request?.method || "GET", url: redactUrl(e.request?.url || ""), status: e.response?.status || 0,
        statusText: e.response?.statusText || "", requestHeaders: redactHeaders(e.request?.headers),
        responseBodySnippet: e.response?.content?.text ? redactText(e.response.content.text.slice(0, 1200)) : undefined, timestamp: e.startedDateTime || ""
      }));
      setFailures(bad.slice(-40).reverse());
    });
    const probe = `(() => {
      const errs = [...document.querySelectorAll('vite-error-overlay,nextjs-portal')].map(n => n.shadowRoot?.textContent?.trim().slice(0, 1800)).filter(Boolean);
      const el = $0; if (!el) return { devErrors: errs, pageUrl: location.href };
      const fk = Object.keys(el).find(k => k.startsWith('__reactFiber$') || k.startsWith('__reactInternalInstance$'));
      let chain = [], src, line; let f = fk ? el[fk] : (el.__vueParentComponent || el.__vue__);
      for (let i = 0; i < 16 && f; i++, f = f.return || f.parent || f.$parent) {
        const t = f.type || f.$options, n = typeof t === 'function' ? (t.displayName || t.name) : (t?.displayName || t?.name || t?.__name || t?.render?.displayName || t?.render?.name);
        if (n) chain.push(n);
        src ||= f._debugSource?.fileName || t?.__file;
        line ||= f._debugSource?.lineNumber;
        if (!src && typeof f._debugStack?.stack === 'string') { const m = /\\((?:https?:\\/\\/[^/]+)?([^():\\s]+):(\\d+):\\d+\\)/.exec(f._debugStack.stack); if (m) { src = m[1]; line = +m[2]; } }
      }
      return { selector: el.tagName.toLowerCase() + (el.id ? '#' + el.id : ''), componentName: chain[0], chain, sourceFile: src, lineNumber: line, devErrors: errs, pageUrl: location.href };
    })()`;
    chrome.devtools.inspectedWindow.eval(probe, (r, e) => { if (!e && r) setNodeInfo(r as typeof nodeInfo); });
  }, []);

  useEffect(() => {
    scan();
    const onReq = (req: chrome.devtools.network.Request) => { if ((req.response?.status ?? 0) >= 400) scan(); };
    chrome.devtools.network.onRequestFinished.addListener(onReq);
    return () => chrome.devtools.network.onRequestFinished.removeListener(onReq);
  }, [scan]);

  return (
    <div className="scroll-y" style={{ display: "flex", flexDirection: "column", gap: 10 }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
        <strong>FuFuCode F12 诊断 (零黄条 HAR + 组件透视)</strong>
        <div className="chip-row">
          <button className="btn-ghost" onClick={scan}>刷新</button>
          <button className="btn-ghost" onClick={async () => {
            try {
              const r = await rpc.toggleErrorCapture(tabId);
              setCapturing(r.attached);
              setStatus(r.attached ? "Console 捕获已开启" : "已停止");
            } catch (e) { setStatus(e instanceof Error ? e.message : String(e)); }
          }}>{capturing ? "停止抓错" : "附加 Console"}</button>
          <button className="btn-primary" onClick={async () => {
            const cleanUrl = redactUrl(nodeInfo.pageUrl || "");
            const txt = [
              ...(nodeInfo.devErrors?.length ? ["## 开发报错", ...nodeInfo.devErrors.map(redactText)] : []),
              ...(failures.length ? ["## 4xx/5xx 请求", ...failures.slice(0, 15).map((f) => `- [${f.status}] ${f.method} \`${f.url}\`${f.responseBodySnippet ? `\n  \`\`\`\n  ${f.responseBodySnippet.slice(0, 500)}\n  \`\`\`` : ""}`)] : []),
              ...(nodeInfo.selector ? [`## $0: \`${nodeInfo.selector}\` (${nodeInfo.componentName || "-"} ${nodeInfo.sourceFile ? `${nodeInfo.sourceFile}:${nodeInfo.lineNumber ?? 1}` : ""})`] : [])
            ].join("\n");
            const r = await rpc.panelCollect({ tabId, url: cleanUrl, kind: "F12 诊断", title: `HAR(${failures.length})`, content: txt });
            setStatus(r.ok ? r.message || "已发送" : "发送失败");
          }}>送入 FuFuCode</button>
        </div>
      </div>
      {status && <div className="banner-info">{status}</div>}
      {nodeInfo.selector && <div className="card-box"><b>$0</b> <code>{nodeInfo.selector}</code> {nodeInfo.componentName && `· ${nodeInfo.componentName}`} {nodeInfo.sourceFile && `(${nodeInfo.sourceFile}:${nodeInfo.lineNumber ?? 1})`}</div>}
      <div className="card-box"><b>异常请求 ({failures.length})</b>{failures.map((f, i) => <div key={i} style={{ marginTop: 6, fontSize: 12 }}><span style={{ color: "#ef4444" }}>[{f.status}]</span> {f.method} <code>{f.url}</code></div>)}</div>
    </div>
  );
}
