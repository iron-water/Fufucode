import { useState } from "preact/hooks";
import type { ShortcutWorkflow, TabAttachMode, TabBrief } from "../shared/protocol";

export interface DraftImage { id: string; dataUrl: string; mimeType: string; caption?: string; }

export function Composer(p: {
  draft: string; onDraft: (v: string) => void;
  attachments: DraftImage[]; onAddImg: (img: DraftImage) => void; onDelImg: (id: string) => void;
  busy: boolean; queuedTexts: string[];
  model: string; models: { provider: string; id: string; label: string }[];
  thinking: string; thinkingLevels: string[]; executionMode: string;
  tabMode: TabAttachMode; onTabMode: (m: TabAttachMode) => void;
  tabs: TabBrief[]; pinnedTabId: number | null; onPinTab: (id: number | null) => void;
  multiTabIds: number[]; onToggleMulti: (id: number) => void;
  tabOwner: string | null; sessionKey: string; onTakeOver: (tabId: number) => void;
  debuggerOn: boolean; shortcuts: ShortcutWorkflow[];
  onSend: (o: { steer?: boolean; followUp?: boolean }) => void; onSaveDraft: () => void;
  onStop: () => void; onDequeue: () => void;
  onModel: (prov: string, id: string) => void; onThinking: (l: string) => void; onMode: (m: string) => void;
  onCompact: () => void; onInspect: () => void; onCapture: () => void; onCollectMd: () => void;
  onToggleDbg: () => void; onSendDbg: () => void; onOpenTeach: () => void; onRunShortcut: (sc: ShortcutWorkflow) => void;
}) {
  const [showTabs, setShowTabs] = useState(false);
  const [showSlash, setShowSlash] = useState(false);
  const activeTab = p.tabs.find((t) => t.active);

  const readFiles = (files: FileList | null) => {
    if (!files) return;
    for (const f of Array.from(files)) {
      if (!f.type.startsWith("image/")) continue;
      const r = new FileReader();
      r.onload = () => typeof r.result === "string" && p.onAddImg({ id: `img_${Date.now()}_${Math.random().toString(36).slice(2, 5)}`, dataUrl: r.result, mimeType: f.type, caption: f.name });
      r.readAsDataURL(f);
    }
  };

  return (
    <div className="composer" onDragOver={(e) => e.preventDefault()} onDrop={(e) => { e.preventDefault(); readFiles(e.dataTransfer?.files ?? null); }}>
      {activeTab && p.tabOwner && p.tabOwner !== p.sessionKey && (
        <div className="banner-warn"><span>此标签页正被会话 ({p.tabOwner}) 占用</span><button className="btn-ghost" onClick={() => p.onTakeOver(activeTab.tabId)}>接管</button></div>
      )}

      <div className="chip-row" style={{ fontSize: 11.5 }}>
        <select className="select" style={{ padding: "3px 5px", fontSize: 11.5 }} value={p.tabMode} onChange={(e) => { const m = (e.target as HTMLSelectElement).value as TabAttachMode; p.onTabMode(m); setShowTabs(m === "add"); }}>
          <option value="follow">跟随当前页</option><option value="pin">固定标签</option><option value="add">多标签 (@tabs)</option><option value="none">不附带</option>
        </select>
        {p.tabMode === "pin" && (
          <select className="select" style={{ flex: 1, minWidth: 0, padding: "3px 5px", fontSize: 11.5 }} value={p.pinnedTabId ?? ""} onChange={(e) => p.onPinTab((e.target as HTMLSelectElement).value ? +(e.target as HTMLSelectElement).value : null)}>
            <option value="">选择标签页…</option>{p.tabs.map((t) => <option key={t.tabId} value={t.tabId}>{t.title.slice(0, 42)}</option>)}
          </select>
        )}
        {p.tabMode === "add" && <button className="btn-ghost" onClick={() => setShowTabs((v) => !v)}>已选 {p.multiTabIds.length} 页</button>}
        {p.tabMode === "follow" && activeTab && <span style={{ flex: 1, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", color: "var(--muted)" }}>{activeTab.title}</span>}
      </div>

      {showTabs && <div className="card-box" style={{ maxHeight: 110, overflowY: "auto" }}>{p.tabs.map((t) => <label key={t.tabId} style={{ display: "flex", gap: 6, fontSize: 12 }}><input type="checkbox" checked={p.multiTabIds.includes(t.tabId)} onChange={() => p.onToggleMulti(t.tabId)} /><span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{t.title}</span></label>)}</div>}

      <div className="chip-row">
        <button className="btn-ghost" onClick={p.onInspect}>⌖ 拾取</button>
        <button className="btn-ghost" onClick={p.onCapture}>✂ 截图</button>
        <button className="btn-ghost" onClick={p.onCollectMd}>正文 MD</button>
        <button className={`btn-ghost ${p.debuggerOn ? "active" : ""}`} onClick={p.onToggleDbg}>{p.debuggerOn ? "抓错中" : "抓错"}</button>
        {p.debuggerOn && <button className="btn-ghost" onClick={p.onSendDbg}>提取报错</button>}
        <button className="btn-ghost" onClick={p.onOpenTeach}>● Teach</button>
        <button className={`btn-ghost ${showSlash ? "active" : ""}`} onClick={() => setShowSlash((v) => !v)}>/{p.shortcuts.length}</button>
      </div>

      {showSlash && <div className="card-box" style={{ maxHeight: 110, overflowY: "auto" }}>{p.shortcuts.length === 0 ? <span style={{ color: "var(--muted)" }}>暂无快捷指令</span> : p.shortcuts.map((s) => <div key={s.id} style={{ display: "flex", justifyContent: "space-between", marginBottom: 3 }}><span><code>/{s.slash}</code> {s.title}</span><button className="btn-ghost" onClick={() => { setShowSlash(false); p.onRunShortcut(s); }}>运行</button></div>)}</div>}

      {p.attachments.length > 0 && <div className="chip-row">{p.attachments.map((a) => <div key={a.id} style={{ position: "relative", width: 58, height: 42, border: "1px solid var(--border)", borderRadius: 6, overflow: "hidden" }}><img src={a.dataUrl} style={{ width: "100%", height: "100%", objectFit: "cover" }} /><button onClick={() => p.onDelImg(a.id)} style={{ position: "absolute", top: 1, right: 1, background: "#000a", color: "#fff", border: 0, cursor: "pointer", fontSize: 10 }}>✕</button></div>)}</div>}

      {p.queuedTexts.length > 0 && <div className="banner-info" style={{ display: "flex", justifyContent: "space-between" }}><span>排队：{p.queuedTexts.length}</span><button className="btn-ghost" onClick={p.onDequeue}>撤回队尾</button></div>}

      <textarea className="textarea" rows={3} placeholder="Enter 发送，Shift+Enter 换行，支持粘贴/拖入截图…" value={p.draft}
        onInput={(e) => p.onDraft((e.target as HTMLTextAreaElement).value)}
        onPaste={(e) => { const dt = new DataTransfer(); for (const it of Array.from(e.clipboardData?.items ?? [])) if (it.type.startsWith("image/")) { const f = it.getAsFile(); if (f) dt.items.add(f); } if (dt.files.length) readFiles(dt.files); }}
        onKeyDown={(e) => { if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); if (p.draft.trim() || p.attachments.length) p.onSend(p.busy ? { steer: true } : {}); } }} />

      <div style={{ display: "flex", justifyContent: "space-between", gap: 5, flexWrap: "wrap" }}>
        <div className="chip-row">
          <select className="select" style={{ maxWidth: 128, padding: "3px 5px", fontSize: 11.5 }} value={p.model} onChange={(e) => { const id = (e.target as HTMLSelectElement).value; p.onModel(p.models.find((m) => m.id === id)?.provider ?? "fumo", id); }}>
            {p.models.length ? p.models.map((m) => <option key={`${m.provider}/${m.id}`} value={m.id}>{m.label}</option>) : <option value={p.model}>{p.model || "默认模型"}</option>}
          </select>
          <select className="select" style={{ padding: "3px 5px", fontSize: 11.5 }} value={p.thinking} onChange={(e) => p.onThinking((e.target as HTMLSelectElement).value)}>{p.thinkingLevels.map((l) => <option key={l} value={l}>T:{l}</option>)}</select>
          <select className="select" style={{ padding: "3px 5px", fontSize: 11.5 }} value={p.executionMode} onChange={(e) => p.onMode((e.target as HTMLSelectElement).value)}><option value="manual">manual</option><option value="auto">auto</option><option value="full">full</option></select>
          <button className="btn-ghost" onClick={p.onCompact}>压缩</button>
        </div>
        <div className="chip-row">
          <button className="btn-ghost" onClick={p.onSaveDraft} disabled={!p.draft.trim() && !p.attachments.length}>存草稿</button>
          {p.busy ? (
            <>
              <button className="btn-danger" onClick={p.onStop}>⏹</button>
              <button className="btn-ghost" onClick={() => p.onSend({ followUp: true })} disabled={!p.draft.trim() && !p.attachments.length}>排队</button>
              <button className="btn-primary" onClick={() => p.onSend({ steer: true })} disabled={!p.draft.trim() && !p.attachments.length}>插话</button>
            </>
          ) : (
            <button className="btn-primary" onClick={() => p.onSend({})} disabled={!p.draft.trim() && !p.attachments.length}>↵</button>
          )}
        </div>
      </div>
    </div>
  );
}
