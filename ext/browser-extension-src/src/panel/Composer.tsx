import React, { useRef, useState } from "react";
import {
  Bug,
  Camera,
  Crosshair,
  FileCode2,
  Mic,
  Send,
  Square,
  Trash2,
  Undo2,
  Zap
} from "lucide-react";
import type { ShortcutWorkflow, TabAttachMode, TabBrief } from "../shared/protocol";

export interface DraftImageAttachment {
  id: string;
  dataUrl: string;
  mimeType: string;
  caption?: string;
}

interface ComposerProps {
  draft: string;
  onDraftChange: (v: string) => void;
  attachments: DraftImageAttachment[];
  onAddAttachment: (img: DraftImageAttachment) => void;
  onRemoveAttachment: (id: string) => void;
  busy: boolean;
  queuedTexts: string[];
  model: string;
  models: { provider: string; id: string; label: string }[];
  thinking: string;
  thinkingLevels: string[];
  executionMode: string;
  tabMode: TabAttachMode;
  onTabModeChange: (m: TabAttachMode) => void;
  tabs: TabBrief[];
  pinnedTabId: number | null;
  onPinTabChange: (id: number | null) => void;
  selectedMultiTabIds: number[];
  onToggleMultiTab: (id: number) => void;
  currentTabOwner: string | null;
  activeSessionKey: string;
  onTakeOverTab: (tabId: number) => void;
  debuggerAttached: boolean;
  shortcuts: ShortcutWorkflow[];
  onSend: (opts: { steer?: boolean; followUp?: boolean }) => void;
  onSendToHostDraft: () => void;
  onStop: () => void;
  onDequeueLast: () => void;
  onModelChange: (provider: string, modelId: string) => void;
  onThinkingChange: (level: string) => void;
  onExecutionModeChange: (mode: string) => void;
  onCompact: () => void;
  onInspectPro: () => void;
  onCaptureRegion: () => void;
  onCollectMarkdown: () => void;
  onToggleDebugger: () => void;
  onSendDiagnostics: () => void;
  onOpenTeach: () => void;
  onRunShortcut: (sc: ShortcutWorkflow) => void;
}

export function Composer(props: ComposerProps) {
  const {
    draft,
    onDraftChange,
    attachments,
    onAddAttachment,
    onRemoveAttachment,
    busy,
    queuedTexts,
    model,
    models,
    thinking,
    thinkingLevels,
    executionMode,
    tabMode,
    onTabModeChange,
    tabs,
    pinnedTabId,
    onPinTabChange,
    selectedMultiTabIds,
    onToggleMultiTab,
    currentTabOwner,
    activeSessionKey,
    onTakeOverTab,
    debuggerAttached,
    shortcuts,
    onSend,
    onSendToHostDraft,
    onStop,
    onDequeueLast,
    onModelChange,
    onThinkingChange,
    onExecutionModeChange,
    onCompact,
    onInspectPro,
    onCaptureRegion,
    onCollectMarkdown,
    onToggleDebugger,
    onSendDiagnostics,
    onOpenTeach,
    onRunShortcut
  } = props;

  const [showTabsPicker, setShowTabsPicker] = useState(false);
  const [showSlashMenu, setShowSlashMenu] = useState(false);
  const activeTab = tabs.find((t) => t.active);
  const textareaRef = useRef<HTMLTextAreaElement>(null);

  const handleFiles = async (files: FileList | null) => {
    if (!files) return;
    for (const file of Array.from(files)) {
      if (!file.type.startsWith("image/")) continue;
      const reader = new FileReader();
      reader.onload = () => {
        if (typeof reader.result === "string") {
          onAddAttachment({
            id: `img_${Date.now()}_${Math.random().toString(36).slice(2, 6)}`,
            dataUrl: reader.result,
            mimeType: file.type,
            caption: file.name
          });
        }
      };
      reader.readAsDataURL(file);
    }
  };

  const tabConflict = Boolean(
    activeTab && currentTabOwner && currentTabOwner !== activeSessionKey
  );

  return (
    <div
      className="composer"
      onDragOver={(e) => {
        e.preventDefault();
      }}
      onDrop={(e) => {
        e.preventDefault();
        void handleFiles(e.dataTransfer.files);
      }}
    >
      {tabConflict && activeTab && (
        <div className="banner-warn">
          <span>该标签页当前归属另一会话 ({currentTabOwner})</span>
          <button className="btn-ghost" onClick={() => onTakeOverTab(activeTab.tabId)}>
            接管此标签页
          </button>
        </div>
      )}

      {/* Tab Context Bar */}
      <div className="chip-row" style={{ fontSize: 11.5 }}>
        <select
          className="select"
          style={{ padding: "3px 6px", fontSize: 11.5 }}
          value={tabMode}
          onChange={(e) => {
            const m = e.target.value as TabAttachMode;
            onTabModeChange(m);
            if (m === "add") setShowTabsPicker(true);
            else setShowTabsPicker(false);
          }}
        >
          <option value="follow">跟随当前页</option>
          <option value="pin">固定标签页</option>
          <option value="add">多标签 (@tabs)</option>
          <option value="none">不附带标签</option>
        </select>

        {tabMode === "pin" && (
          <select
            className="select"
            style={{ flex: 1, minWidth: 0, padding: "3px 6px", fontSize: 11.5 }}
            value={pinnedTabId ?? ""}
            onChange={(e) => onPinTabChange(e.target.value ? Number(e.target.value) : null)}
          >
            <option value="">选择标签页…</option>
            {tabs.map((t) => (
              <option key={t.tabId} value={t.tabId}>
                {t.title.slice(0, 42)}
              </option>
            ))}
          </select>
        )}

        {tabMode === "add" && (
          <button className="btn-ghost" onClick={() => setShowTabsPicker((v) => !v)}>
            已选 {selectedMultiTabIds.length} 个标签
          </button>
        )}

        {tabMode === "follow" && activeTab && (
          <span
            style={{
              flex: 1,
              minWidth: 0,
              whiteSpace: "nowrap",
              overflow: "hidden",
              textOverflow: "ellipsis",
              color: "var(--muted)"
            }}
            title={activeTab.url}
          >
            {activeTab.title}
          </span>
        )}
      </div>

      {showTabsPicker && (
        <div
          className="card-box"
          style={{ maxHeight: 130, overflowY: "auto", display: "flex", flexDirection: "column", gap: 4 }}
        >
          {tabs.map((t) => (
            <label key={t.tabId} style={{ display: "flex", alignItems: "center", gap: 6, fontSize: 12, cursor: "pointer" }}>
              <input
                type="checkbox"
                checked={selectedMultiTabIds.includes(t.tabId)}
                onChange={() => onToggleMultiTab(t.tabId)}
              />
              <span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{t.title}</span>
            </label>
          ))}
        </div>
      )}

      {/* Browser Native Superpower Strip */}
      <div className="chip-row">
        <button className="btn-ghost" onClick={onInspectPro} title="Inspect Pro 元素与组件拾取 (Ctrl+Shift+X)">
          <Crosshair size={12} />
          <span>拾取</span>
        </button>
        <button className="btn-ghost" onClick={onCaptureRegion} title="区域截图与画笔标注 (Ctrl+Shift+S)">
          <Camera size={12} />
          <span>截图</span>
        </button>
        <button className="btn-ghost" onClick={onCollectMarkdown} title="提纯整页正文 (Readability → Markdown)">
          <FileCode2 size={12} />
          <span>正文 MD</span>
        </button>
        <button
          className={`btn-ghost ${debuggerAttached ? "active" : ""}`}
          onClick={onToggleDebugger}
          title="显式授权本标签页 Debugger Console/Network 抓错"
        >
          <Bug size={12} />
          <span>{debuggerAttached ? "抓错中" : "抓错"}</span>
        </button>
        {debuggerAttached && (
          <button className="btn-ghost" onClick={onSendDiagnostics}>
            提取报错
          </button>
        )}
        <button className="btn-ghost" onClick={onOpenTeach} title="录制交互 + 语音旁白生成 /shortcut">
          <Mic size={12} />
          <span>Teach</span>
        </button>
        <button
          className={`btn-ghost ${showSlashMenu ? "active" : ""}`}
          onClick={() => setShowSlashMenu((v) => !v)}
          title="快捷指令 / 定时工作流"
        >
          <Zap size={12} />
          <span>/{shortcuts.length}</span>
        </button>
      </div>

      {showSlashMenu && (
        <div className="card-box" style={{ maxHeight: 140, overflowY: "auto", display: "flex", flexDirection: "column", gap: 4 }}>
          {shortcuts.length === 0 ? (
            <div style={{ fontSize: 12, color: "var(--muted)" }}>暂无快捷工作流，点击 Teach 录制生成。</div>
          ) : (
            shortcuts.map((sc) => (
              <div
                key={sc.id}
                style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 6, fontSize: 12 }}
              >
                <span>
                  <code>/{sc.slash}</code> · {sc.title}
                </span>
                <button
                  className="btn-ghost"
                  onClick={() => {
                    setShowSlashMenu(false);
                    onRunShortcut(sc);
                  }}
                >
                  运行
                </button>
              </div>
            ))
          )}
        </div>
      )}

      {/* Attachments preview */}
      {attachments.length > 0 && (
        <div className="chip-row">
          {attachments.map((att) => (
            <div
              key={att.id}
              style={{
                position: "relative",
                border: "1px solid var(--border)",
                borderRadius: 6,
                overflow: "hidden",
                width: 62,
                height: 46
              }}
            >
              <img src={att.dataUrl} alt={att.caption || "shot"} style={{ width: "100%", height: "100%", objectFit: "cover" }} />
              <button
                onClick={() => onRemoveAttachment(att.id)}
                title="移除图片"
                style={{
                  position: "absolute",
                  top: 2,
                  right: 2,
                  background: "rgba(0,0,0,.72)",
                  color: "#fff",
                  border: 0,
                  borderRadius: 4,
                  padding: 2,
                  cursor: "pointer"
                }}
              >
                <Trash2 size={10} />
              </button>
            </div>
          ))}
        </div>
      )}

      {/* Queue indicator */}
      {queuedTexts.length > 0 && (
        <div className="banner-info" style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
          <span>排队等待发送：{queuedTexts.length} 条</span>
          <button className="btn-ghost" onClick={onDequeueLast}>
            <Undo2 size={12} />
            <span>撤回队尾</span>
          </button>
        </div>
      )}

      {/* Main Prompt Box */}
      <textarea
        ref={textareaRef}
        className="textarea"
        rows={3}
        placeholder="输入指令（Enter 发送，Shift+Enter 换行，支持粘贴或拖入截图）…"
        value={draft}
        onChange={(e) => onDraftChange(e.target.value)}
        onPaste={(e) => {
          const items = e.clipboardData?.items;
          if (!items) return;
          for (const item of Array.from(items)) {
            if (item.type.startsWith("image/")) {
              const f = item.getAsFile();
              if (f) {
                const dt = new DataTransfer();
                dt.items.add(f);
                void handleFiles(dt.files);
              }
            }
          }
        }}
        onKeyDown={(e) => {
          if (e.key === "Enter" && !e.shiftKey) {
            e.preventDefault();
            if (draft.trim() || attachments.length > 0) {
              onSend(busy ? { steer: true } : {});
            }
          }
        }}
      />

      {/* Footer Model / Thinking / Mode + Send Controls */}
      <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", gap: 6, flexWrap: "wrap" }}>
        <div className="chip-row" style={{ fontSize: 11.5 }}>
          <select
            className="select"
            style={{ maxWidth: 135, padding: "3px 5px", fontSize: 11.5 }}
            value={model}
            onChange={(e) => {
              const found = models.find((m) => m.id === e.target.value);
              onModelChange(found?.provider ?? "fumo", e.target.value);
            }}
          >
            {models.length === 0 ? (
              <option value={model || ""}>{model || "默认模型"}</option>
            ) : (
              models.map((m) => (
                <option key={`${m.provider}/${m.id}`} value={m.id}>
                  {m.label}
                </option>
              ))
            )}
          </select>

          <select
            className="select"
            style={{ padding: "3px 5px", fontSize: 11.5 }}
            value={thinking}
            onChange={(e) => onThinkingChange(e.target.value)}
            title="思考深度"
          >
            {thinkingLevels.map((lvl) => (
              <option key={lvl} value={lvl}>
                T:{lvl}
              </option>
            ))}
          </select>

          <select
            className="select"
            style={{ padding: "3px 5px", fontSize: 11.5 }}
            value={executionMode}
            onChange={(e) => onExecutionModeChange(e.target.value)}
            title="执行审批模式"
          >
            <option value="manual">manual</option>
            <option value="auto">auto</option>
            <option value="full">full</option>
          </select>

          <button className="btn-ghost" onClick={onCompact} title="压缩上下文">
            压缩
          </button>
        </div>

        <div className="chip-row">
          <button
            className="btn-ghost"
            onClick={onSendToHostDraft}
            disabled={!draft.trim() && attachments.length === 0}
            title="仅投递到宿主输入框（App/FUI 草稿），不立即触发回复"
          >
            存草稿
          </button>

          {busy ? (
            <>
              <button className="btn-danger" onClick={onStop} title="停止当前输出">
                <Square size={11} />
                <span>停止</span>
              </button>
              <button
                className="btn-ghost"
                onClick={() => onSend({ followUp: true })}
                disabled={!draft.trim() && attachments.length === 0}
              >
                排队
              </button>
              <button
                className="btn-primary"
                onClick={() => onSend({ steer: true })}
                disabled={!draft.trim() && attachments.length === 0}
              >
                插话
              </button>
            </>
          ) : (
            <button
              className="btn-primary"
              onClick={() => onSend({})}
              disabled={!draft.trim() && attachments.length === 0}
            >
              <Send size={12} />
            </button>
          )}
        </div>
      </div>
    </div>
  );
}
