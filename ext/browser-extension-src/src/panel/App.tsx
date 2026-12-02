import { useCallback, useEffect, useMemo, useRef, useState } from "preact/hooks";
import { createRpcProxy } from "../shared/rpc";
import { renderSafeMarkdown } from "../shared/markdown";
import type { BackgroundRpc } from "../background/main";
import type { DevSiteContext, ExtensionUiRequestDto, InspectProResult, PendingConfirmationRequest, RecordedStep, RelayHostEndpoint, SessionSnapshotDto, ShortcutWorkflow, TabAttachMode, TabBrief, WorkspaceTreeDto } from "../shared/protocol";
import { Composer, type DraftImage } from "./Composer";
import { GitDiffPane, InspectPane, SettingsModal, TeachModal } from "./Panels";

const rpc = createRpcProxy<BackgroundRpc>();

export function App() {
  const isFullTab = useMemo(() => new URLSearchParams(location.search).get("mode") === "fulltab", []);
  const [drawerTab, setDrawerTab] = useState<"chat" | "tree" | "diff" | "inspect">("chat");
  const [rightTab, setRightTab] = useState<"diff" | "inspect">("diff");

  const [hosts, setHosts] = useState<RelayHostEndpoint[]>([]);
  const [selectedHostId, setSelectedHostId] = useState<string | null>(null);
  const [nativeConnected, setNativeConnected] = useState(false);
  const [nativeError, setNativeError] = useState<string | null>(null);
  const [reverseConnected, setReverseConnected] = useState(false);

  const [tree, setTree] = useState<WorkspaceTreeDto | null>(null);
  const [snapshot, setSnapshot] = useState<SessionSnapshotDto | null>(null);
  const [streamText, setStreamText] = useState(""), [streamThink, setStreamThink] = useState("");
  const [activeTools, setActiveTools] = useState<{ toolCallId: string; toolName: string }[]>([]);
  const [models, setModels] = useState<{ provider: string; id: string; label: string }[]>([]);
  const [thinkingLevels, setThinkingLevels] = useState(["off", "low", "medium", "high", "xhigh", "max"]);

  const [tabs, setTabs] = useState<TabBrief[]>([]);
  const [activeTabInfo, setActiveTabInfo] = useState<{ tabId?: number; title: string; url: string; siteContext?: DevSiteContext | null } | null>(null);
  const [tabMode, setTabMode] = useState<TabAttachMode>("follow");
  const [pinnedTabId, setPinnedTabId] = useState<number | null>(null);
  const [multiTabIds, setMultiTabIds] = useState<number[]>([]);
  const [debuggerOn, setDebuggerOn] = useState(false);

  const [draft, setDraft] = useState("");
  const [attachments, setAttachments] = useState<DraftImage[]>([]);
  const [inspectResult, setInspectResult] = useState<InspectProResult | null>(null);
  const [pendingUi, setPendingUi] = useState<ExtensionUiRequestDto[]>([]);
  const [reverseConfirms, setReverseConfirms] = useState<PendingConfirmationRequest[]>([]);
  const [uiTexts, setUiTexts] = useState<Record<string, string>>({});

  const [teachOpen, setTeachOpen] = useState(false);
  const [teachState, setTeachState] = useState<{ recording: boolean; steps: RecordedStep[] }>({ recording: false, steps: [] });
  const [shortcuts, setShortcuts] = useState<ShortcutWorkflow[]>([]);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [sensitiveDomains, setSensitiveDomains] = useState<string[]>([]);
  const [toast, setToast] = useState<string | null>(null);
  const bottomRef = useRef<HTMLDivElement>(null);

  const flash = useCallback((m: string) => { setToast(m); setTimeout(() => setToast((p) => (p === m ? null : p)), 3000); }, []);

  const refreshMeta = useCallback(async (sid?: string | null) => {
    const [t, m] = await Promise.all([rpc.workspaceTree().catch(() => null), rpc.getModels(sid || "").catch(() => null)]);
    if (t) setTree(t as WorkspaceTreeDto);
    if (m && typeof m === "object") {
      // eslint-disable-next-line @typescript-eslint/no-explicit-any
      const d = m as any;
      setModels(d.models ?? []);
      if (Array.isArray(d.thinkingLevels)) setThinkingLevels(d.thinkingLevels);
    }
  }, []);

  const openSession = useCallback(async (sid: string) => {
    try {
      const snap = (await rpc.openSession(sid)) as SessionSnapshotDto;
      setSnapshot(snap); setPendingUi(snap?.pendingUi ?? []); setStreamText(""); setStreamThink(""); setActiveTools([]);
      if (!isFullTab) setDrawerTab("chat");
      void refreshMeta(sid);
    } catch (e) { flash(e instanceof Error ? e.message : String(e)); }
  }, [flash, isFullTab, refreshMeta]);

  const boot = useCallback(async () => {
    const res = await rpc.initPanel();
    setHosts(res.hosts ?? []); setSelectedHostId(res.selectedHostId); setNativeConnected(res.nativeConnected); setNativeError(res.nativeError);
    setTabs(res.tabs ?? []); setActiveTabInfo(res.activeTab); setTeachState(res.teachState); setShortcuts(res.shortcuts ?? []);
    setSensitiveDomains(res.customSensitiveDomains ?? []); setReverseConfirms(res.pendingConfirmations ?? []);
    if (res.selectedHostId) {
      const t = (await rpc.workspaceTree().catch(() => null)) as WorkspaceTreeDto | null;
      if (t) {
        setTree(t);
        const sid = res.activeSessionId || t.activeSessionId || t.projects?.[0]?.sessions?.[0]?.id;
        if (sid) await openSession(sid); else void refreshMeta(null);
      }
    }
  }, [openSession, refreshMeta]);

  useEffect(() => {
    void boot();
    const port = chrome.runtime.connect({ name: "fufucode-panel" });
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    port.onMessage.addListener((m: any) => {
      if (!m?.t) return;
      if (m.t === "native:state") { setNativeConnected(Boolean(m.connected)); setNativeError(m.error ?? null); }
      else if (m.t === "host:reverseState") setReverseConnected(Boolean(m.connected));
      else if (m.t === "tab:activeChanged") { setActiveTabInfo(m.tab); void rpc.listTabs().then(setTabs).catch(() => {}); }
      else if (m.t === "teach:state") setTeachState(m.state);
      else if (m.t === "reverse:confirmRequested") setReverseConfirms((p) => [...p.filter((x) => x.confirmId !== m.request.confirmId), m.request]);
      else if (m.t === "reverse:confirmClosed") setReverseConfirms((p) => p.filter((x) => x.confirmId !== m.confirmId));
      else if (m.t === "draft:attachment") { setAttachments((p) => [...p, { id: `att_${Date.now()}`, dataUrl: m.dataUrl, mimeType: "image/png", caption: m.note }]); if (m.note) setDraft((d) => (d ? `${d}\n${m.note}` : m.note)); }
      else if (m.t === "draft:inspect") { const r = m.inspect as InspectProResult; setInspectResult(r); setRightTab("inspect"); if (!isFullTab) setDrawerTab("inspect"); if (r.screenshotDataUrl) setAttachments((p) => [...p, { id: `i_${Date.now()}`, dataUrl: r.screenshotDataUrl!, mimeType: "image/png", caption: r.selector }]); }
      else if (m.t === "draft:collect") setDraft((d) => `${d ? d + "\n\n" : ""}【${m.payload.kind || "采集"} · ${m.payload.title}】\n${m.payload.url}\n\n${m.payload.content}`);
      else if (m.t === "relay:frame" && m.frame) {
        const { t: ft, payload: fp = {} } = m.frame;
        if (ft === "snapshot") { setSnapshot(fp); setPendingUi(fp.pendingUi ?? []); setStreamText(""); setStreamThink(""); setActiveTools([]); }
        else if (ft === "text_delta") setStreamText((s) => s + String(fp.delta ?? ""));
        else if (ft === "thinking_delta") setStreamThink((s) => s + String(fp.delta ?? ""));
        else if (ft === "tool_start") setActiveTools((a) => [...a, { toolCallId: fp.toolCallId, toolName: fp.toolName }]);
        else if (ft === "tool_end") setActiveTools((a) => a.filter((x) => x.toolCallId !== fp.toolCallId));
        else if ((ft === "turn_end" || ft === "history_sync") && m.sessionId) void openSession(m.sessionId);
        else if (ft === "ui_requested") setPendingUi((p) => [...p.filter((x) => x.id !== fp.id), fp]);
        else if (ft === "ui_closed") setPendingUi((p) => p.filter((x) => x.id !== fp.id));
        else if (ft === "approval_decided") setPendingUi((p) => p.filter((x) => x.id !== fp.approvalId && x.id !== fp.requestId));
        else if (ft === "mode_changed") setSnapshot((p) => p ? { ...p, session: { ...p.session, executionMode: fp.mode } } : p);
        else if (ft === "status") setSnapshot((p) => p ? { ...p, session: { ...p.session, activity: fp.activity ?? p.session.activity, model: fp.model ?? p.session.model, thinking: fp.thinking ?? p.session.thinking, executionMode: fp.executionMode ?? p.session.executionMode }, queuedTexts: fp.queuedTexts ?? p.queuedTexts } : p);
      }
    });
    return () => port.disconnect();
  }, [boot, isFullTab, openSession]);

  useEffect(() => { bottomRef.current?.scrollIntoView({ behavior: "smooth" }); }, [snapshot?.entries.length, streamText, activeTools.length]);

  const activeSessionId = snapshot?.session.id ?? null;
  const activeProjectPath = snapshot?.session.projectPath ?? tree?.activeProjectPath ?? null;
  const busy = snapshot?.session.activity === "Running" || snapshot?.session.activity === "Compacting";
  const currentTab = tabs.find((t) => t.active);
  const selectedHost = hosts.find((h) => h.id === selectedHostId);
  const online = selectedHost?.hostType === "native" ? nativeConnected : reverseConnected || Boolean(selectedHost);

  const withTabContext = (raw: string) => {
    const picked = tabMode === "follow" ? (currentTab ? [currentTab] : [])
      : tabMode === "pin" ? tabs.filter((t) => t.tabId === pinnedTabId)
      : tabMode === "add" ? tabs.filter((t) => multiTabIds.includes(t.tabId)) : [];
    if (!picked.length) return raw;
    return `${picked.map((t) => `<chrome-tab id="${t.tabId}" title="${t.title.replace(/"/g, "&quot;")}" url="${t.url}" />`).join("\n")}\n\n${raw}`;
  };

  const renderTree = () => (
    <div className="scroll-y" style={{ display: "flex", flexDirection: "column", gap: 8 }}>
      <div style={{ display: "flex", justifyContent: "space-between" }}>
        <b>项目与会话</b>
        <button className="btn-ghost" onClick={async () => {
          const p = prompt("项目本地路径（留空使用当前工作区）：", activeProjectPath || "");
          if (p === null) return;
          const snap = (await rpc.createSession(p.trim() || activeProjectPath || "", "浏览器协同会话")) as SessionSnapshotDto;
          setSnapshot(snap); setPendingUi(snap.pendingUi ?? []); void refreshMeta(snap.session.id); if (!isFullTab) setDrawerTab("chat");
        }}>+ 新建</button>
      </div>
      {(tree?.projects ?? []).map((proj) => (
        <div key={proj.id} className="card-box" style={{ padding: 7 }}>
          <div style={{ fontWeight: 600, fontSize: 12, marginBottom: 4, display: "flex", justifyContent: "space-between" }}>
            <span title={proj.path}>{proj.name}</span>
            <button className="btn-ghost" style={{ padding: "1px 6px" }} onClick={async () => { const s = (await rpc.createSession(proj.id)) as SessionSnapshotDto; setSnapshot(s); void refreshMeta(s.session.id); if (!isFullTab) setDrawerTab("chat"); }}>+</button>
          </div>
          {proj.sessions.map((s) => (
            <div key={s.id} onClick={() => void openSession(s.id)} style={{ display: "flex", alignItems: "center", gap: 4, padding: "4px 6px", borderRadius: 6, cursor: "pointer", background: s.id === activeSessionId ? "var(--accent-soft)" : "transparent", border: s.id === activeSessionId ? "1px solid var(--accent)" : "1px solid transparent" }}>
              <span className={s.activity === "Running" ? "dot-live" : "dot-off"} style={{ opacity: s.activity === "Running" ? 1 : 0.35 }} />
              <span style={{ flex: 1, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", fontSize: 12 }}>{s.name}</span>
              {s.pendingApprovals > 0 && <span style={{ fontSize: 10, padding: "0 4px", borderRadius: 4, background: "var(--warn)", color: "#000", fontWeight: 700 }}>{s.pendingApprovals}</span>}
              <button className="btn-ghost" style={{ padding: "1px 4px" }} title="分叉" onClick={async (e) => { e.stopPropagation(); const c = (await rpc.forkSession(s.id)) as SessionSnapshotDto; setSnapshot(c); void refreshMeta(c.session.id); }}>⑂</button>
              <button className="btn-ghost" style={{ padding: "1px 4px" }} title="重命名" onClick={async (e) => { e.stopPropagation(); const n = prompt("重命名：", s.name); if (n) { await rpc.patchSession(s.id, n); void refreshMeta(activeSessionId); } }}>✎</button>
              <button className="btn-ghost" style={{ padding: "1px 4px" }} title="删除" onClick={async (e) => { e.stopPropagation(); if (confirm(`删除“${s.name}”？`)) { await rpc.deleteSession(s.id); void refreshMeta(null); } }}>✕</button>
            </div>
          ))}
        </div>
      ))}
    </div>
  );

  return (
    <div className="shell">
      {/* Topbar */}
      <div className="topbar">
        <span className={online ? "dot-live" : "dot-off"} />
        <select className="select" style={{ flex: 1, minWidth: 0 }} value={selectedHostId ?? ""} onChange={async (e) => { const id = (e.target as HTMLSelectElement).value; await rpc.selectHost(id); setSelectedHostId(id); await refreshMeta(null); }}>
          {hosts.length === 0 ? <option value="">未检测到运行中宿主</option> : hosts.map((h) => <option key={h.id} value={h.id}>{h.label}{h.sessionTitle ? ` · ${h.sessionTitle}` : ""}</option>)}
        </select>
        <button className="btn-ghost" onClick={() => void boot()} title="刷新">⟳</button>
        {activeSessionId && <button className="btn-ghost" onClick={() => { const cmd = `fufucode --project "${activeProjectPath || "."}" --resume ${activeSessionId}`; void navigator.clipboard.writeText(cmd); flash("已复制：" + cmd); }} title="终端接力">&gt;_</button>}
        {!isFullTab && <button className="btn-ghost" onClick={() => void rpc.openFullTab()} title="全屏控制台">⊞</button>}
        <button className="btn-ghost" onClick={() => setSettingsOpen(true)} title="配对与安全设置">⚙</button>
      </div>

      {!isFullTab && (
        <div className="topbar" style={{ padding: "4px 10px", gap: 4 }}>
          {(["chat", "tree", "diff", "inspect"] as const).map((t) => (
            <button key={t} className={`btn-ghost ${drawerTab === t ? "active" : ""}`} onClick={() => setDrawerTab(t)}>
              {{ chat: "对话", tree: "会话树", diff: "Diff", inspect: "Inspect" }[t]}
            </button>
          ))}
        </div>
      )}

      {activeTabInfo?.siteContext && (
        <div className="topbar" style={{ background: "var(--accent-soft)", justifyContent: "space-between", padding: "5px 10px" }}>
          <span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", fontWeight: 500 }}>{activeTabInfo.siteContext.label}</span>
          <div className="chip-row">
            <button className="btn-ghost" onClick={async () => { if (!activeTabInfo.tabId) return; const c = await rpc.collectMarkdown(activeTabInfo.tabId); setDraft(`请排查 ${activeTabInfo.siteContext?.label}：\n${c.url}\n\n${c.content.slice(0, 6000)}`); }}>排查</button>
            <button className="btn-ghost" onClick={async () => { if (!activeTabInfo.tabId) return; const c = await rpc.collectMarkdown(activeTabInfo.tabId); setDraft(`结合本地 Diff 审查 ${activeTabInfo.siteContext?.label}：\n${c.url}\n\n${c.content.slice(0, 6000)}`); }}>审 Diff</button>
          </div>
        </div>
      )}

      {toast && <div className="banner-info" style={{ margin: "6px 10px 0" }}>{toast}</div>}

      <div className="workspace-grid">
        {isFullTab && <div className="col-left">{renderTree()}</div>}
        <div className="col-center">
          {!isFullTab && drawerTab === "tree" && renderTree()}
          {!isFullTab && drawerTab === "diff" && <GitDiffPane projectPath={activeProjectPath} />}
          {!isFullTab && drawerTab === "inspect" && <InspectPane inspect={inspectResult} onInject={(r) => { setDraft((d) => `${d ? d + "\n\n" : ""}## Inspect Pro <${r.tagName}>\n- CSS: \`${r.selector}\`\n- Playwright: \`${r.playwrightSelector}\`\n${r.framework.componentName ? `- 组件: \`${r.framework.componentName}\` (${r.framework.sourceFile || ""})\n` : ""}\`\`\`html\n${r.outerHtmlSnippet}\n\`\`\``); setDrawerTab("chat"); }} onCopy={(s) => { void navigator.clipboard.writeText(s); flash("已复制"); }} />}

          {(isFullTab || drawerTab === "chat") && (
            <>
              <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", padding: "5px 10px", borderBottom: "1px solid var(--border)", fontSize: 11.5, color: "var(--muted)" }}>
                <span>{snapshot?.entries.length ?? 0} 条记录</span>
                <div className="chip-row">
                  {snapshot?.hasMoreEntries && <button className="btn-ghost" onClick={async () => { const id = snapshot.entries[0]?.id; if (!activeSessionId || !id) return; const d = (await rpc.getEntries(activeSessionId, id, 30)) as { entries?: SessionSnapshotDto["entries"]; hasMore?: boolean }; if (d?.entries?.length) setSnapshot((p) => p ? { ...p, entries: [...d.entries!, ...p.entries], hasMoreEntries: Boolean(d.hasMore) } : p); }}>更早</button>}
                  <button className="btn-ghost" onClick={() => { if (!snapshot?.entries.length) return; void navigator.clipboard.writeText(snapshot.entries.map((e) => `### ${e.role}\n${e.blocks.map((b) => b.text || "").join("\n")}`).join("\n\n---\n\n")); flash("已复制对话 Markdown"); }}>导出 MD</button>
                  <button className="btn-ghost" onClick={async () => { try { const r = await rpc.exportGif(activeSessionId || "default"); Object.assign(document.createElement("a"), { href: r.dataUrl, download: `fufucode-${Date.now()}.gif` }).click(); flash(`已导出 ${r.frameCount} 帧 GIF`); } catch (e) { flash(e instanceof Error ? e.message : String(e)); } }}>导出 GIF</button>
                </div>
              </div>

              <div className="scroll-y">
                {(snapshot?.entries ?? []).map((entry) => {
                  const tools = entry.blocks.filter((b) => b.kind === "ToolCall" || b.kind === "ToolResult");
                  const normal = entry.blocks.filter((b) => b.kind !== "ToolCall" && b.kind !== "ToolResult");
                  return (
                    <div key={entry.id} className={`msg ${entry.role === "user" ? "user" : ""}`}>
                      <div className="msg-role"><span>{entry.role === "user" ? "你" : "Fufucode"}</span><span>{entry.timestampUtc ? new Date(entry.timestampUtc).toLocaleTimeString() : ""}</span></div>
                      {tools.length > 0 && <details className="tool-pill"><summary>{tools.filter((b) => b.kind === "ToolCall").length || tools.length} 步工具调用</summary>{tools.map((b, i) => <pre key={i}><b>{b.toolName || b.kind}</b>{b.arguments ? `\n${b.arguments.slice(0, 600)}` : ""}{b.output ? `\n→ ${b.output.slice(0, 600)}` : ""}</pre>)}</details>}
                      {normal.map((b, i) => b.kind === "Thinking" && b.text ? <details key={i} className="tool-pill"><summary>思考过程</summary><pre style={{ whiteSpace: "pre-wrap" }}>{b.text}</pre></details>
                        : b.kind === "Image" && b.data ? <img key={i} src={`data:${b.mimeType || "image/png"};base64,${b.data}`} style={{ maxWidth: "100%", borderRadius: 6, marginTop: 4 }} />
                        : b.text ? <div key={i} className="msg-body" dangerouslySetInnerHTML={{ __html: renderSafeMarkdown(b.text) }} /> : null)}
                    </div>
                  );
                })}
                {(streamThink || streamText || activeTools.length > 0) && (
                  <div className="msg" style={{ borderColor: "rgba(75,188,224,0.45)" }}>
                    <div className="msg-role"><span>Fufucode · 输出中</span><span className="dot-live" /></div>
                    {streamThink && <details className="tool-pill" open><summary>思考中…</summary><pre style={{ whiteSpace: "pre-wrap" }}>{streamThink}</pre></details>}
                    {activeTools.map((t) => <div key={t.toolCallId} className="banner-info" style={{ marginBottom: 4 }}>调用：<b>{t.toolName}</b></div>)}
                    {streamText && <div className="msg-body" dangerouslySetInnerHTML={{ __html: renderSafeMarkdown(streamText) }} />}
                  </div>
                )}
                <div ref={bottomRef} />
              </div>

              {(pendingUi.length > 0 || reverseConfirms.length > 0) && (
                <div style={{ display: "flex", flexDirection: "column", gap: 6, padding: "6px 10px 0" }}>
                  {reverseConfirms.map((c) => (
                    <div key={c.confirmId} className="card-box" style={{ borderColor: "var(--warn)", background: "rgba(245,158,11,0.1)" }}>
                      <b>扩展安全确认 · {c.domain}</b><div style={{ fontSize: 12 }}>{c.reason}</div>
                      <pre className="code-block">{c.summary}</pre>
                      <div className="chip-row" style={{ justifyContent: "flex-end" }}>
                        <button className="btn-danger" onClick={() => void rpc.decideConfirm(c.confirmId, false)}>拒绝</button>
                        <button className="btn-primary" onClick={() => void rpc.decideConfirm(c.confirmId, true)}>允许一次</button>
                      </div>
                    </div>
                  ))}
                  {pendingUi.map((req) => (
                    <div key={req.id} className="card-box" style={{ borderColor: "var(--accent)" }}>
                      <b>{req.title || "请求确认"}</b>
                      {req.message && <div style={{ fontSize: 12, marginTop: 3, whiteSpace: "pre-wrap" }}>{req.message}</div>}
                      {req.command && <pre className="code-block">{req.command}</pre>}
                      {req.method === "confirm" && (
                        <div className="chip-row" style={{ justifyContent: "flex-end", marginTop: 6 }}>
                          <button className="btn-danger" onClick={async () => { await rpc.uiResponse(activeSessionId!, req.id, "deny", undefined, true); setPendingUi((p) => p.filter((x) => x.id !== req.id)); }}>拒绝</button>
                          {req.allowSession && <button className="btn-ghost" onClick={async () => { await rpc.uiResponse(activeSessionId!, req.id, "approve-session"); setPendingUi((p) => p.filter((x) => x.id !== req.id)); }}>本会话允许</button>}
                          <button className="btn-primary" onClick={async () => { await rpc.uiResponse(activeSessionId!, req.id, "approve"); setPendingUi((p) => p.filter((x) => x.id !== req.id)); }}>允许</button>
                        </div>
                      )}
                      {req.method === "select" && <div className="chip-row" style={{ marginTop: 6 }}>{(req.options ?? []).map((o) => <button key={o} className="btn-ghost" onClick={async () => { await rpc.uiResponse(activeSessionId!, req.id, undefined, o); setPendingUi((p) => p.filter((x) => x.id !== req.id)); }}>{o}</button>)}<button className="btn-danger" onClick={async () => { await rpc.uiResponse(activeSessionId!, req.id, undefined, undefined, true); setPendingUi((p) => p.filter((x) => x.id !== req.id)); }}>取消</button></div>}
                      {(req.method === "input" || req.method === "editor") && (
                        <div style={{ display: "flex", flexDirection: "column", gap: 6, marginTop: 6 }}>
                          {req.method === "input" ? <input className="input" value={uiTexts[req.id] ?? req.prefill ?? ""} onInput={(e) => setUiTexts((p) => ({ ...p, [req.id]: (e.target as HTMLInputElement).value }))} /> : <textarea className="textarea" rows={3} value={uiTexts[req.id] ?? req.prefill ?? ""} onInput={(e) => setUiTexts((p) => ({ ...p, [req.id]: (e.target as HTMLTextAreaElement).value }))} />}
                          <div className="chip-row" style={{ justifyContent: "flex-end" }}>
                            <button className="btn-danger" onClick={async () => { await rpc.uiResponse(activeSessionId!, req.id, undefined, undefined, true); setPendingUi((p) => p.filter((x) => x.id !== req.id)); }}>取消</button>
                            <button className="btn-primary" onClick={async () => { await rpc.uiResponse(activeSessionId!, req.id, undefined, uiTexts[req.id] ?? req.prefill ?? ""); setPendingUi((p) => p.filter((x) => x.id !== req.id)); }}>提交</button>
                          </div>
                        </div>
                      )}
                    </div>
                  ))}
                </div>
              )}

              <Composer
                draft={draft} onDraft={setDraft} attachments={attachments} onAddImg={(i) => setAttachments((p) => [...p, i])} onDelImg={(id) => setAttachments((p) => p.filter((x) => x.id !== id))}
                busy={busy} queuedTexts={snapshot?.queuedTexts ?? []} model={snapshot?.session.model ?? ""} models={models}
                thinking={snapshot?.session.thinking ?? "off"} thinkingLevels={thinkingLevels} executionMode={snapshot?.session.executionMode ?? "manual"}
                tabMode={tabMode} onTabMode={setTabMode} tabs={tabs} pinnedTabId={pinnedTabId} onPinTab={setPinnedTabId}
                multiTabIds={multiTabIds} onToggleMulti={(id) => setMultiTabIds((p) => p.includes(id) ? p.filter((x) => x !== id) : [...p, id])}
                tabOwner={currentTab?.inChatKey ?? null} sessionKey={activeSessionId || "default"}
                onTakeOver={async (id) => setTabs(await rpc.takeOverTab(id, activeSessionId || "default", snapshot?.session.name || "协同"))}
                debuggerOn={debuggerOn} shortcuts={shortcuts}
                onSend={async ({ steer, followUp }) => {
                  if (!activeSessionId) return flash("请先新建或打开会话");
                  await rpc.sendPrompt(activeSessionId, withTabContext(draft.trim()), attachments.map((a) => ({ data: a.dataUrl.split(",")[1] || a.dataUrl, mimeType: a.mimeType })), Boolean(steer), Boolean(followUp));
                  setDraft(""); setAttachments([]);
                }}
                onSaveDraft={async () => {
                  const r = await rpc.panelCollect({ title: activeTabInfo?.title || "草稿", url: activeTabInfo?.url || "", kind: "直投", content: draft.trim(), images: attachments.map((a) => ({ data: a.dataUrl, mimeType: a.mimeType, caption: a.caption })) });
                  flash(r.message || "已投递草稿"); setDraft(""); setAttachments([]);
                }}
                onStop={() => void (activeSessionId && rpc.stopSession(activeSessionId))}
                onDequeue={async () => { const r = (await rpc.dequeueLast(activeSessionId!)) as { ok?: boolean; text?: string }; if (r?.ok && r.text) setDraft(r.text); }}
                onModel={async (prov, id) => setSnapshot((await rpc.setModel(activeSessionId!, prov, id)) as SessionSnapshotDto)}
                onThinking={async (l) => setSnapshot((await rpc.setThinking(activeSessionId!, l)) as SessionSnapshotDto)}
                onMode={async (m) => setSnapshot((await rpc.setMode(activeSessionId!, m)) as SessionSnapshotDto)}
                onCompact={() => void (activeSessionId && rpc.compactSession(activeSessionId).then(() => flash("已压缩上下文")))}
                onInspect={async () => { const r = await rpc.inspectPro(); if (!("cancelled" in r)) { setInspectResult(r); setRightTab("inspect"); if (!isFullTab) setDrawerTab("inspect"); } }}
                onCapture={async () => { const r = await rpc.captureRegion(); if (!r.cancelled && r.dataUrl) { setAttachments((p) => [...p, { id: `c_${Date.now()}`, dataUrl: r.dataUrl!, mimeType: "image/png", caption: r.note }]); if (r.note) setDraft((d) => (d ? `${d}\n${r.note}` : r.note!)); } }}
                onCollectMd={async () => { const c = await rpc.collectMarkdown(); setDraft((d) => `${d ? d + "\n\n" : ""}【整页 · ${c.title}】\n${c.url}\n\n${c.content.slice(0, 8000)}`); flash("已提纯 Markdown"); }}
                onToggleDbg={async () => { const r = await rpc.toggleErrorCapture(); setDebuggerOn(r.attached); }}
                onSendDbg={async () => { const d = await rpc.getDiagnostics(); setDraft((p) => `${p ? p + "\n\n" : ""}## 页面报错\n${d.consoleErrors.map((e) => `- [${e.level}] ${e.text}`).join("\n")}\n${d.networkFailures.map((f) => `- [${f.status}] ${f.url}`).join("\n")}`); }}
                onOpenTeach={() => setTeachOpen(true)}
                onRunShortcut={(sc) => setDraft(sc.prompt)}
              />
            </>
          )}
        </div>

        {isFullTab && (
          <div className="col-right">
            <div className="topbar" style={{ gap: 4 }}>
              <button className={`btn-ghost ${rightTab === "diff" ? "active" : ""}`} onClick={() => setRightTab("diff")}>Git Diff</button>
              <button className={`btn-ghost ${rightTab === "inspect" ? "active" : ""}`} onClick={() => setRightTab("inspect")}>Inspect Pro</button>
            </div>
            {rightTab === "diff" ? <GitDiffPane projectPath={activeProjectPath} /> : <InspectPane inspect={inspectResult} onInject={(r) => setDraft((d) => `${d ? d + "\n\n" : ""}\`${r.selector}\` / \`${r.playwrightSelector}\``)} onCopy={(s) => void navigator.clipboard.writeText(s)} />}
          </div>
        )}
      </div>

      <TeachModal open={teachOpen} recording={teachState.recording} steps={teachState.steps} activeUrl={activeTabInfo?.url || ""} onSave={async (sc) => { setShortcuts(await rpc.saveShortcut(sc)); flash(`已保存 /${sc.slash}`); }} onClose={() => setTeachOpen(false)} />
      <SettingsModal open={settingsOpen} hosts={hosts} nativeConnected={nativeConnected} nativeError={nativeError} sensitiveDomains={sensitiveDomains} onReload={boot} onClose={() => setSettingsOpen(false)} />
    </div>
  );
}
