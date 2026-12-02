import React, { useCallback, useEffect, useMemo, useState } from "react";
import { FolderTree, GitBranch, MessageSquare, Plus, Split, Trash2, Edit3, Crosshair } from "lucide-react";
import type {
  DevSiteContext,
  ExtensionUiRequestDto,
  InspectProResult,
  PendingConfirmationRequest,
  RelayHostEndpoint,
  SessionSnapshotDto,
  ShortcutWorkflow,
  TabAttachMode,
  TabBrief,
  WorkspaceTreeDto
} from "../shared/protocol";
import { HostSwitcher } from "./HostSwitcher";
import { SiteContextBar } from "./SiteContextBar";
import { Transcript } from "./Transcript";
import { UiDialogs } from "./UiDialogs";
import { Composer, type DraftImageAttachment } from "./Composer";
import { TeachModal } from "./TeachModal";
import { GitDiffPane } from "./GitDiffPane";
import { InspectPane } from "./InspectPane";
import { SettingsModal } from "./SettingsModal";

export function App() {
  const isFullTab = useMemo(() => new URLSearchParams(window.location.search).get("mode") === "fulltab", []);
  const [drawerTab, setDrawerTab] = useState<"chat" | "tree" | "diff" | "inspect">(isFullTab ? "chat" : "chat");
  const [rightTab, setRightTab] = useState<"diff" | "inspect">("diff");

  const [hosts, setHosts] = useState<RelayHostEndpoint[]>([]);
  const [selectedHostId, setSelectedHostId] = useState<string | null>(null);
  const [nativeConnected, setNativeConnected] = useState(false);
  const [nativeError, setNativeError] = useState<string | null>(null);
  const [reverseConnected, setReverseConnected] = useState(false);

  const [tree, setTree] = useState<WorkspaceTreeDto | null>(null);
  const [snapshot, setSnapshot] = useState<SessionSnapshotDto | null>(null);
  const [streamingText, setStreamingText] = useState("");
  const [streamingThinking, setStreamingThinking] = useState("");
  const [activeTools, setActiveTools] = useState<{ toolCallId: string; toolName: string }[]>([]);
  const [models, setModels] = useState<{ provider: string; id: string; label: string }[]>([]);
  const [thinkingLevels, setThinkingLevels] = useState<string[]>(["off", "low", "medium", "high", "xhigh", "max"]);

  const [tabs, setTabs] = useState<TabBrief[]>([]);
  const [activeTabInfo, setActiveTabInfo] = useState<{
    tabId?: number;
    title: string;
    url: string;
    siteContext?: DevSiteContext | null;
  } | null>(null);
  const [tabMode, setTabMode] = useState<TabAttachMode>("follow");
  const [pinnedTabId, setPinnedTabId] = useState<number | null>(null);
  const [selectedMultiTabIds, setSelectedMultiTabIds] = useState<number[]>([]);
  const [debuggerAttached, setDebuggerAttached] = useState(false);

  const [draft, setDraft] = useState("");
  const [attachments, setAttachments] = useState<DraftImageAttachment[]>([]);
  const [inspectResult, setInspectResult] = useState<InspectProResult | null>(null);
  const [pendingUi, setPendingUi] = useState<ExtensionUiRequestDto[]>([]);
  const [pendingReverseConfirms, setPendingReverseConfirms] = useState<PendingConfirmationRequest[]>([]);

  const [teachOpen, setTeachOpen] = useState(false);
  const [teachState, setTeachState] = useState<{ recording: boolean; steps: any[] }>({ recording: false, steps: [] });
  const [shortcuts, setShortcuts] = useState<ShortcutWorkflow[]>([]);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [customSensitiveDomains, setCustomSensitiveDomains] = useState<string[]>([]);
  const [toast, setToast] = useState<string | null>(null);

  const showToast = useCallback((msg: string) => {
    setToast(msg);
    setTimeout(() => setToast((prev) => (prev === msg ? null : prev)), 3200);
  }, []);

  const refreshTreeAndModels = useCallback(async (sid?: string | null) => {
    const [treeRes, modelsRes] = await Promise.all([
      chrome.runtime.sendMessage({ t: "session:workspaceTree" }).catch(() => null),
      chrome.runtime.sendMessage({ t: "session:getModels", sessionId: sid || "" }).catch(() => null)
    ]);
    if (treeRes?.ok && treeRes.tree) {
      setTree(treeRes.tree);
    }
    if (modelsRes?.ok && modelsRes.data) {
      setModels(modelsRes.data.models ?? []);
      if (Array.isArray(modelsRes.data.thinkingLevels)) {
        setThinkingLevels(modelsRes.data.thinkingLevels);
      }
    }
  }, []);

  const openSession = useCallback(
    async (sessionId: string) => {
      const res = await chrome.runtime.sendMessage({ t: "session:open", sessionId });
      if (!res?.ok) {
        showToast(res?.error || "打开会话失败");
        return;
      }
      setSnapshot(res.snapshot);
      setPendingUi(res.snapshot?.pendingUi ?? []);
      setStreamingText("");
      setStreamingThinking("");
      setActiveTools([]);
      if (!isFullTab) setDrawerTab("chat");
      void refreshTreeAndModels(sessionId);
    },
    [isFullTab, refreshTreeAndModels, showToast]
  );

  const initPanel = useCallback(async () => {
    const res = await chrome.runtime.sendMessage({ t: "panel:init" });
    if (!res?.ok) return;
    setHosts(res.hosts ?? []);
    setSelectedHostId(res.selectedHostId ?? null);
    setNativeConnected(Boolean(res.nativeConnected));
    setNativeError(res.nativeError ?? null);
    setTabs(res.tabs ?? []);
    setActiveTabInfo(res.activeTab ?? null);
    setTeachState(res.teachState ?? { recording: false, steps: [] });
    setShortcuts(res.shortcuts ?? []);
    setCustomSensitiveDomains(res.customSensitiveDomains ?? []);
    setPendingReverseConfirms(res.pendingConfirmations ?? []);

    if (res.selectedHostId) {
      const treeRes = await chrome.runtime.sendMessage({ t: "session:workspaceTree" }).catch(() => null);
      if (treeRes?.ok && treeRes.tree) {
        const t = treeRes.tree as WorkspaceTreeDto;
        setTree(t);
        const autoSid = res.activeSessionId || t.activeSessionId || t.projects?.[0]?.sessions?.[0]?.id;
        if (autoSid) {
          await openSession(autoSid);
        } else {
          void refreshTreeAndModels(null);
        }
      }
    }
  }, [openSession, refreshTreeAndModels]);

  useEffect(() => {
    void initPanel();
    const port = chrome.runtime.connect({ name: "fufucode-panel" });

    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    port.onMessage.addListener((msg: any) => {
      if (!msg || typeof msg.t !== "string") return;

      if (msg.t === "native:state") {
        setNativeConnected(Boolean(msg.connected));
        setNativeError(msg.error ?? null);
      } else if (msg.t === "host:reverseState") {
        setReverseConnected(Boolean(msg.connected));
      } else if (msg.t === "tab:activeChanged") {
        setActiveTabInfo(msg.tab);
        chrome.runtime.sendMessage({ t: "tab:list" }).then((r) => {
          if (r?.ok) setTabs(r.tabs ?? []);
        });
      } else if (msg.t === "teach:state") {
        setTeachState(msg.state);
      } else if (msg.t === "reverse:confirmRequested") {
        setPendingReverseConfirms((p) => [...p.filter((x) => x.confirmId !== msg.request.confirmId), msg.request]);
      } else if (msg.t === "reverse:confirmClosed") {
        setPendingReverseConfirms((p) => p.filter((x) => x.confirmId !== msg.confirmId));
      } else if (msg.t === "draft:attachment") {
        setAttachments((p) => [
          ...p,
          { id: `att_${Date.now()}`, dataUrl: msg.dataUrl, mimeType: "image/png", caption: msg.note || msg.title }
        ]);
        if (msg.note) setDraft((d) => (d ? `${d}\n${msg.note}` : msg.note));
        showToast("已将截图标注添加到草稿");
      } else if (msg.t === "draft:inspect") {
        const res = msg.inspect as InspectProResult;
        setInspectResult(res);
        setRightTab("inspect");
        if (!isFullTab) setDrawerTab("inspect");
        if (res.screenshotDataUrl) {
          setAttachments((p) => [
            ...p,
            { id: `insp_${Date.now()}`, dataUrl: res.screenshotDataUrl!, mimeType: "image/png", caption: res.selector }
          ]);
        }
      } else if (msg.t === "draft:collect") {
        const p = msg.payload;
        const snippet = `【${p.kind || "网页采集"} · ${p.title}】\n${p.url}\n\n${p.content}`;
        setDraft((d) => (d ? `${d}\n\n${snippet}` : snippet));
        showToast("已采集网页内容到输入草稿");
      } else if (msg.t === "relay:frame") {
        const frame = msg.frame;
        if (!frame) return;
        const fType = frame.t;
        const payload = frame.payload ?? {};

        if (fType === "snapshot") {
          setSnapshot(payload);
          setPendingUi(payload.pendingUi ?? []);
          setStreamingText("");
          setStreamingThinking("");
          setActiveTools([]);
        } else if (fType === "text_delta") {
          setStreamingText((s) => s + String(payload.delta ?? ""));
        } else if (fType === "thinking_delta") {
          setStreamingThinking((s) => s + String(payload.delta ?? ""));
        } else if (fType === "tool_start") {
          setActiveTools((t) => [...t, { toolCallId: payload.toolCallId, toolName: payload.toolName }]);
        } else if (fType === "tool_end") {
          setActiveTools((t) => t.filter((x) => x.toolCallId !== payload.toolCallId));
        } else if (fType === "turn_end" || fType === "history_sync") {
          const sid = msg.sessionId;
          if (sid) void openSession(sid);
        } else if (fType === "ui_requested") {
          setPendingUi((p) => [...p.filter((x) => x.id !== payload.id), payload]);
        } else if (fType === "ui_closed") {
          setPendingUi((p) => p.filter((x) => x.id !== payload.id));
        } else if (fType === "approval_decided") {
          setPendingUi((p) => p.filter((x) => x.id !== payload.approvalId && x.id !== payload.requestId));
        } else if (fType === "mode_changed") {
          setSnapshot((prev) =>
            prev ? { ...prev, session: { ...prev.session, executionMode: payload.mode } } : prev
          );
        } else if (fType === "status") {
          setSnapshot((prev) =>
            prev
              ? {
                  ...prev,
                  session: {
                    ...prev.session,
                    activity: payload.activity ?? prev.session.activity,
                    model: payload.model ?? prev.session.model,
                    thinking: payload.thinking ?? prev.session.thinking,
                    executionMode: payload.executionMode ?? prev.session.executionMode
                  },
                  queuedTexts: payload.queuedTexts ?? prev.queuedTexts
                }
              : prev
          );
        }
      }
    });

    return () => {
      port.disconnect();
    };
  }, [initPanel, isFullTab, openSession, showToast]);

  const activeSessionId = snapshot?.session.id ?? null;
  const activeProjectPath = snapshot?.session.projectPath ?? tree?.activeProjectPath ?? null;
  const busy = snapshot?.session.activity === "Running" || snapshot?.session.activity === "Compacting";

  const buildPromptWithTabContext = (rawText: string): string => {
    let contextTabs: TabBrief[] = [];
    if (tabMode === "follow") {
      const a = tabs.find((t) => t.active);
      if (a) contextTabs = [a];
    } else if (tabMode === "pin" && pinnedTabId !== null) {
      const p = tabs.find((t) => t.tabId === pinnedTabId);
      if (p) contextTabs = [p];
    } else if (tabMode === "add") {
      contextTabs = tabs.filter((t) => selectedMultiTabIds.includes(t.tabId));
    }
    if (!contextTabs.length) return rawText;
    const tags = contextTabs
      .map((t) => `<chrome-tab id="${t.tabId}" title="${t.title.replace(/"/g, "&quot;")}" url="${t.url}" />`)
      .join("\n");
    return `${tags}\n\n${rawText}`;
  };

  const handleSend = async (opts: { steer?: boolean; followUp?: boolean }) => {
    if (!activeSessionId) {
      showToast("请先新建或选择一个会话");
      return;
    }
    const text = buildPromptWithTabContext(draft.trim());
    const images = attachments.map((a) => ({
      data: a.dataUrl.includes(",") ? a.dataUrl.split(",")[1] : a.dataUrl,
      mimeType: a.mimeType
    }));
    const res = await chrome.runtime.sendMessage({
      t: "session:prompt",
      sessionId: activeSessionId,
      text,
      images,
      steer: opts.steer,
      followUp: opts.followUp
    });
    if (!res?.ok) {
      showToast(res?.error || "发送失败");
      return;
    }
    setDraft("");
    setAttachments([]);
  };

  const handleSendToHostDraft = async () => {
    const res = await chrome.runtime.sendMessage({
      t: "panel:collect",
      title: activeTabInfo?.title || "浏览器协同草稿",
      url: activeTabInfo?.url || "",
      kind: "浏览器直投",
      content: draft.trim(),
      images: attachments.map((a) => ({ data: a.dataUrl, mimeType: a.mimeType, caption: a.caption }))
    });
    if (res?.ok) {
      setDraft("");
      setAttachments([]);
      showToast(res.message || "已投入宿主草稿");
    } else {
      showToast(res?.error || "投递失败");
    }
  };

  const handleInjectInspect = (res: InspectProResult) => {
    const lines = [
      `## Inspect Pro 元素信息`,
      `- 标签: \`<${res.tagName}>\``,
      `- CSS 选择器: \`${res.selector}\``,
      `- Playwright: \`${res.playwrightSelector}\``,
      `- 盒模型: ${res.rect.width}×${res.rect.height} (DPR ${res.rect.dpr})`,
      res.framework.kind !== "unknown"
        ? `- ${res.framework.kind.toUpperCase()} 组件: \`${res.framework.componentName || ""}\` (${res.framework.componentChain.slice(0, 5).join(" ← ")})`
        : "",
      res.framework.sourceFile
        ? `- 源码线索: \`${res.framework.sourceFile}:${res.framework.lineNumber ?? 1}\``
        : "",
      "```html",
      res.outerHtmlSnippet,
      "```"
    ].filter(Boolean);
    setDraft((d) => (d ? `${d}\n\n${lines.join("\n")}` : lines.join("\n")));
    if (!isFullTab) setDrawerTab("chat");
  };

  const currentTab = tabs.find((t) => t.active);

  const renderTree = () => (
    <div className="scroll-y" style={{ display: "flex", flexDirection: "column", gap: 8 }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
        <strong style={{ fontSize: 12 }}>项目与会话树</strong>
        <button
          className="btn-ghost"
          onClick={async () => {
            const p = window.prompt("输入项目本地路径（留空使用当前宿主工作区）：", activeProjectPath || "");
            if (p === null) return;
            const res = await chrome.runtime.sendMessage({
              t: "session:create",
              project: p.trim() || activeProjectPath || "",
              name: "浏览器协同会话"
            });
            if (res?.ok && res.snapshot) {
              setSnapshot(res.snapshot);
              setPendingUi(res.snapshot.pendingUi ?? []);
              void refreshTreeAndModels(res.snapshot.session?.id);
              if (!isFullTab) setDrawerTab("chat");
            } else {
              showToast(res?.error || "创建失败");
            }
          }}
        >
          <Plus size={12} />
          <span>新建会话</span>
        </button>
      </div>

      {(tree?.projects ?? []).map((proj) => (
        <div key={proj.id} className="card-box" style={{ padding: 7 }}>
          <div style={{ fontWeight: 600, fontSize: 12, marginBottom: 4, display: "flex", justifyContent: "space-between" }}>
            <span title={proj.path}>{proj.name}</span>
            <button
              className="btn-ghost"
              style={{ padding: "1px 5px", fontSize: 11 }}
              onClick={async () => {
                const res = await chrome.runtime.sendMessage({ t: "session:create", project: proj.id });
                if (res?.ok && res.snapshot) {
                  setSnapshot(res.snapshot);
                  void refreshTreeAndModels(res.snapshot.session?.id);
                  if (!isFullTab) setDrawerTab("chat");
                }
              }}
            >
              +
            </button>
          </div>

          <div style={{ display: "flex", flexDirection: "column", gap: 3 }}>
            {proj.sessions.map((s) => (
              <div
                key={s.id}
                style={{
                  display: "flex",
                  alignItems: "center",
                  gap: 4,
                  padding: "4px 6px",
                  borderRadius: 6,
                  background: s.id === activeSessionId ? "var(--accent-soft)" : "transparent",
                  border: s.id === activeSessionId ? "1px solid var(--accent)" : "1px solid transparent",
                  cursor: "pointer"
                }}
                onClick={() => void openSession(s.id)}
              >
                <span className={s.activity === "Running" ? "dot-live" : "dot-off"} style={{ opacity: s.activity === "Running" ? 1 : 0.35 }} />
                <span style={{ flex: 1, minWidth: 0, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", fontSize: 12 }}>
                  {s.name}
                </span>
                {s.pendingApprovals > 0 && (
                  <span style={{ fontSize: 10, padding: "0 4px", borderRadius: 4, background: "var(--warn)", color: "#000", fontWeight: 700 }}>
                    {s.pendingApprovals}
                  </span>
                )}
                <button
                  className="btn-ghost"
                  style={{ padding: 2 }}
                  title="分叉此会话"
                  onClick={async (e) => {
                    e.stopPropagation();
                    const res = await chrome.runtime.sendMessage({ t: "session:fork", sessionId: s.id });
                    if (res?.ok && res.snapshot) {
                      setSnapshot(res.snapshot);
                      void refreshTreeAndModels(res.snapshot.session?.id);
                    }
                  }}
                >
                  <Split size={10} />
                </button>
                <button
                  className="btn-ghost"
                  style={{ padding: 2 }}
                  title="重命名"
                  onClick={async (e) => {
                    e.stopPropagation();
                    const nextName = window.prompt("重命名会话：", s.name);
                    if (!nextName) return;
                    await chrome.runtime.sendMessage({ t: "session:patch", sessionId: s.id, name: nextName });
                    void refreshTreeAndModels(activeSessionId);
                  }}
                >
                  <Edit3 size={10} />
                </button>
                <button
                  className="btn-ghost"
                  style={{ padding: 2 }}
                  title="删除"
                  onClick={async (e) => {
                    e.stopPropagation();
                    if (!window.confirm(`确认删除会话“${s.name}”？`)) return;
                    await chrome.runtime.sendMessage({ t: "session:delete", sessionId: s.id });
                    void refreshTreeAndModels(null);
                  }}
                >
                  <Trash2 size={10} />
                </button>
              </div>
            ))}
          </div>
        </div>
      ))}
    </div>
  );

  return (
    <div className="shell">
      <HostSwitcher
        hosts={hosts}
        selectedHostId={selectedHostId}
        nativeConnected={nativeConnected}
        reverseConnected={reverseConnected}
        isFullTab={isFullTab}
        activeSessionId={activeSessionId}
        onSelectHost={async (id) => {
          await chrome.runtime.sendMessage({ t: "hosts:select", hostId: id });
          setSelectedHostId(id);
          await refreshTreeAndModels(null);
        }}
        onRefresh={() => void initPanel()}
        onOpenFullTab={() => void chrome.runtime.sendMessage({ t: "ui:openFullTab" })}
        onOpenSettings={() => setSettingsOpen(true)}
        onCopyCliHandoff={() => {
          if (!activeSessionId) return;
          const cmd = `fufucode --project "${activeProjectPath || "."}" --resume ${activeSessionId}`;
          void navigator.clipboard.writeText(cmd);
          showToast("已复制终端接力命令：" + cmd);
        }}
      />

      {!isFullTab && (
        <div
          style={{
            display: "flex",
            gap: 4,
            padding: "5px 10px",
            background: "var(--bg-elev)",
            borderBottom: "1px solid var(--border)"
          }}
        >
          <button className={`btn-ghost ${drawerTab === "chat" ? "active" : ""}`} onClick={() => setDrawerTab("chat")}>
            <MessageSquare size={12} />
            <span>对话</span>
          </button>
          <button className={`btn-ghost ${drawerTab === "tree" ? "active" : ""}`} onClick={() => setDrawerTab("tree")}>
            <FolderTree size={12} />
            <span>会话树</span>
          </button>
          <button className={`btn-ghost ${drawerTab === "diff" ? "active" : ""}`} onClick={() => setDrawerTab("diff")}>
            <GitBranch size={12} />
            <span>Diff</span>
          </button>
          <button className={`btn-ghost ${drawerTab === "inspect" ? "active" : ""}`} onClick={() => setDrawerTab("inspect")}>
            <Crosshair size={12} />
            <span>Inspect</span>
          </button>
        </div>
      )}

      <SiteContextBar
        context={activeTabInfo?.siteContext}
        onSendToChat={async (kind) => {
          if (!activeTabInfo?.tabId) return;
          const col = await chrome.runtime.sendMessage({ t: "tab:collectMarkdown", tabId: activeTabInfo.tabId });
          if (col?.ok && col.collected) {
            const prefix =
              kind === "diff"
                ? `请结合当前本地工作区 Git Diff 一起审查这个 ${activeTabInfo.siteContext?.label}：\n`
                : `请帮我排查这个 ${activeTabInfo.siteContext?.label}：\n`;
            setDraft(`${prefix}${col.collected.url}\n\n${col.collected.content.slice(0, 6000)}`);
            if (!isFullTab) setDrawerTab("chat");
          }
        }}
      />

      {toast && (
        <div className="banner-info" style={{ margin: "6px 10px 0" }}>
          {toast}
        </div>
      )}

      <div className="workspace-grid">
        {isFullTab && <div className="col-left">{renderTree()}</div>}

        <div className="col-center">
          {!isFullTab && drawerTab === "tree" && renderTree()}
          {!isFullTab && drawerTab === "diff" && <GitDiffPane projectPath={activeProjectPath} />}
          {!isFullTab && drawerTab === "inspect" && (
            <InspectPane
              inspect={inspectResult}
              onInjectToDraft={handleInjectInspect}
              onCopy={(t) => {
                void navigator.clipboard.writeText(t);
                showToast("已复制选择器");
              }}
            />
          )}

          {(isFullTab || drawerTab === "chat") && (
            <>
              <Transcript
                entries={snapshot?.entries ?? []}
                streamingText={streamingText}
                streamingThinking={streamingThinking}
                activeTools={activeTools}
                hasMore={Boolean(snapshot?.hasMoreEntries)}
                onLoadMore={async () => {
                  const firstId = snapshot?.entries?.[0]?.id;
                  if (!activeSessionId || !firstId) return;
                  const res = await chrome.runtime.sendMessage({
                    t: "session:getEntries",
                    sessionId: activeSessionId,
                    before: firstId,
                    limit: 30
                  });
                  if (res?.ok && res.data?.entries?.length) {
                    setSnapshot((prev) =>
                      prev
                        ? {
                            ...prev,
                            entries: [...res.data.entries, ...prev.entries],
                            hasMoreEntries: Boolean(res.data.hasMore)
                          }
                        : prev
                    );
                  }
                }}
                onExportMarkdown={() => {
                  if (!snapshot?.entries?.length) return;
                  const md = snapshot.entries
                    .map((e) => `### ${e.role}\n${e.blocks.map((b) => b.text || "").join("\n")}`)
                    .join("\n\n---\n\n");
                  void navigator.clipboard.writeText(md);
                  showToast("已复制会话 Markdown 记录到剪贴板");
                }}
                onExportGif={async () => {
                  const res = await chrome.runtime.sendMessage({
                    t: "gif:export",
                    sessionKey: activeSessionId || "default"
                  });
                  if (!res?.ok || !res.dataUrl) {
                    showToast(res?.error || "GIF 导出失败");
                    return;
                  }
                  const a = document.createElement("a");
                  a.href = res.dataUrl;
                  a.download = `fufucode-run-${Date.now()}.gif`;
                  a.click();
                  showToast(`已导出 ${res.frameCount} 帧运行 GIF`);
                }}
              />

              <UiDialogs
                pendingUi={pendingUi}
                pendingReverseConfirmations={pendingReverseConfirms}
                onRespondUi={async (requestId, decision, value, cancelled) => {
                  if (!activeSessionId) return;
                  await chrome.runtime.sendMessage({
                    t: "session:uiResponse",
                    sessionId: activeSessionId,
                    requestId,
                    decision,
                    value,
                    cancelled
                  });
                  setPendingUi((p) => p.filter((x) => x.id !== requestId));
                }}
                onRespondReverseConfirm={async (confirmId, approved) => {
                  await chrome.runtime.sendMessage({ t: "reverse:decideConfirm", confirmId, approved });
                  setPendingReverseConfirms((p) => p.filter((x) => x.confirmId !== confirmId));
                }}
              />

              <Composer
                draft={draft}
                onDraftChange={setDraft}
                attachments={attachments}
                onAddAttachment={(att) => setAttachments((p) => [...p, att])}
                onRemoveAttachment={(id) => setAttachments((p) => p.filter((x) => x.id !== id))}
                busy={busy}
                queuedTexts={snapshot?.queuedTexts ?? []}
                model={snapshot?.session.model ?? ""}
                models={models}
                thinking={snapshot?.session.thinking ?? "off"}
                thinkingLevels={thinkingLevels}
                executionMode={snapshot?.session.executionMode ?? "manual"}
                tabMode={tabMode}
                onTabModeChange={setTabMode}
                tabs={tabs}
                pinnedTabId={pinnedTabId}
                onPinTabChange={setPinnedTabId}
                selectedMultiTabIds={selectedMultiTabIds}
                onToggleMultiTab={(id) =>
                  setSelectedMultiTabIds((p) => (p.includes(id) ? p.filter((x) => x !== id) : [...p, id]))
                }
                currentTabOwner={currentTab?.inChatKey ?? null}
                activeSessionKey={activeSessionId || "default"}
                onTakeOverTab={async (tabId) => {
                  const res = await chrome.runtime.sendMessage({
                    t: "tab:takeOver",
                    tabId,
                    chatKey: activeSessionId || "default",
                    label: snapshot?.session.name || "协同"
                  });
                  if (res?.ok) setTabs(res.tabs ?? []);
                }}
                debuggerAttached={debuggerAttached}
                shortcuts={shortcuts}
                onSend={handleSend}
                onSendToHostDraft={handleSendToHostDraft}
                onStop={() => void chrome.runtime.sendMessage({ t: "session:stop", sessionId: activeSessionId })}
                onDequeueLast={() =>
                  void chrome.runtime.sendMessage({ t: "session:dequeueLast", sessionId: activeSessionId }).then((r) => {
                    if (r?.ok && r.text) setDraft(r.text);
                  })
                }
                onModelChange={(provider, modelId) =>
                  void chrome.runtime
                    .sendMessage({ t: "session:setModel", sessionId: activeSessionId, provider, modelId })
                    .then((r) => r?.snapshot && setSnapshot(r.snapshot))
                }
                onThinkingChange={(level) =>
                  void chrome.runtime
                    .sendMessage({ t: "session:setThinking", sessionId: activeSessionId, level })
                    .then((r) => r?.snapshot && setSnapshot(r.snapshot))
                }
                onExecutionModeChange={(mode) =>
                  void chrome.runtime
                    .sendMessage({ t: "session:setMode", sessionId: activeSessionId, mode })
                    .then((r) => r?.snapshot && setSnapshot(r.snapshot))
                }
                onCompact={() =>
                  void chrome.runtime
                    .sendMessage({ t: "session:compact", sessionId: activeSessionId })
                    .then(() => showToast("上下文压缩完成"))
                }
                onInspectPro={async () => {
                  const res = await chrome.runtime.sendMessage({ t: "tab:inspectPro" });
                  if (res?.ok && res.inspect && !res.inspect.cancelled) {
                    setInspectResult(res.inspect);
                    setRightTab("inspect");
                    if (!isFullTab) setDrawerTab("inspect");
                  }
                }}
                onCaptureRegion={async () => {
                  const res = await chrome.runtime.sendMessage({ t: "tab:captureRegion" });
                  if (res?.ok && res.capture && !res.capture.cancelled && res.capture.dataUrl) {
                    setAttachments((p) => [
                      ...p,
                      {
                        id: `cap_${Date.now()}`,
                        dataUrl: res.capture.dataUrl,
                        mimeType: "image/png",
                        caption: res.capture.note || "区域截图"
                      }
                    ]);
                    if (res.capture.note) setDraft((d) => (d ? `${d}\n${res.capture.note}` : res.capture.note));
                  }
                }}
                onCollectMarkdown={async () => {
                  const res = await chrome.runtime.sendMessage({ t: "tab:collectMarkdown" });
                  if (res?.ok && res.collected) {
                    const block = `【整页提纯 · ${res.collected.title}】\n${res.collected.url}\n\n${res.collected.content.slice(0, 8000)}`;
                    setDraft((d) => (d ? `${d}\n\n${block}` : block));
                    showToast("已提纯正文 Markdown 到输入框");
                  } else {
                    showToast(res?.error || "采集失败");
                  }
                }}
                onToggleDebugger={async () => {
                  const res = await chrome.runtime.sendMessage({ t: "debugger:toggleErrorCapture" });
                  if (res?.ok) setDebuggerAttached(Boolean(res.attached));
                  else showToast(res?.error || "Debugger 操作失败");
                }}
                onSendDiagnostics={async () => {
                  const res = await chrome.runtime.sendMessage({ t: "debugger:getDiagnostics" });
                  if (res?.ok && res.diagnostics) {
                    const diag = res.diagnostics;
                    const lines = ["## 当前标签页实时报错与网络异常（已脱敏）"];
                    for (const e of diag.consoleErrors ?? []) lines.push(`- [${e.level}] ${e.text} (${e.url || ""})`);
                    for (const f of diag.networkFailures ?? []) lines.push(`- [HTTP ${f.status}] ${f.url} (${f.statusText || ""})`);
                    setDraft((d) => (d ? `${d}\n\n${lines.join("\n")}` : lines.join("\n")));
                  }
                }}
                onOpenTeach={() => setTeachOpen(true)}
                onRunShortcut={(sc) => setDraft(sc.prompt)}
              />
            </>
          )}
        </div>

        {isFullTab && (
          <div className="col-right">
            <div style={{ display: "flex", gap: 4, padding: "6px 10px", borderBottom: "1px solid var(--border)" }}>
              <button className={`btn-ghost ${rightTab === "diff" ? "active" : ""}`} onClick={() => setRightTab("diff")}>
                Git Diff
              </button>
              <button className={`btn-ghost ${rightTab === "inspect" ? "active" : ""}`} onClick={() => setRightTab("inspect")}>
                Inspect Pro
              </button>
            </div>
            {rightTab === "diff" ? (
              <GitDiffPane projectPath={activeProjectPath} />
            ) : (
              <InspectPane
                inspect={inspectResult}
                onInjectToDraft={handleInjectInspect}
                onCopy={(t) => {
                  void navigator.clipboard.writeText(t);
                  showToast("已复制选择器");
                }}
              />
            )}
          </div>
        )}
      </div>

      <TeachModal
        open={teachOpen}
        recording={teachState.recording}
        steps={teachState.steps}
        activeUrl={activeTabInfo?.url || ""}
        onStart={() => void chrome.runtime.sendMessage({ t: "teach:start" })}
        onStop={() => void chrome.runtime.sendMessage({ t: "teach:stop" })}
        onClear={() => void chrome.runtime.sendMessage({ t: "teach:clear" })}
        onSaveShortcut={async (sc) => {
          const res = await chrome.runtime.sendMessage({ t: "teach:saveShortcut", ...sc });
          if (res?.ok) {
            setShortcuts(res.shortcuts ?? []);
            showToast(`快捷指令 /${sc.slash} 已保存`);
          }
        }}
        onClose={() => setTeachOpen(false)}
      />

      <SettingsModal
        open={settingsOpen}
        hosts={hosts}
        nativeConnected={nativeConnected}
        nativeError={nativeError}
        customSensitiveDomains={customSensitiveDomains}
        onPairRemote={async (url, code, label) => {
          const res = await chrome.runtime.sendMessage({ t: "hosts:pairRemote", url, code, label });
          if (res?.ok) await initPanel();
          return res;
        }}
        onRemoveRemote={async (id) => {
          await chrome.runtime.sendMessage({ t: "hosts:removeRemote", id });
          await initPanel();
        }}
        onSaveSensitiveDomains={async (patterns) => {
          await chrome.runtime.sendMessage({ t: "settings:setSensitiveDomains", patterns });
          setCustomSensitiveDomains(patterns);
        }}
        onCopyInstallCmd={() => {
          void navigator.clipboard.writeText(`fufucode browser-relay install --id ${chrome.runtime.id}`);
          showToast("已复制：fufucode browser-relay install --id " + chrome.runtime.id);
        }}
        onClose={() => setSettingsOpen(false)}
      />
    </div>
  );
}
