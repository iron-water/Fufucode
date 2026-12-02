import React, { useEffect, useRef } from "react";
import { Download, Film, FileText } from "lucide-react";
import { renderSafeMarkdown } from "../shared/markdown";
import type { TranscriptEntryDto } from "../shared/protocol";

interface TranscriptProps {
  entries: TranscriptEntryDto[];
  streamingText: string;
  streamingThinking: string;
  activeTools: { toolCallId: string; toolName: string; args?: string }[];
  hasMore: boolean;
  onLoadMore: () => void;
  onExportMarkdown: () => void;
  onExportGif: () => void;
}

export function Transcript(props: TranscriptProps) {
  const { entries, streamingText, streamingThinking, activeTools, hasMore, onLoadMore, onExportMarkdown, onExportGif } =
    props;
  const bottomRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    bottomRef.current?.scrollIntoView({ behavior: "smooth" });
  }, [entries.length, streamingText, activeTools.length]);

  return (
    <div style={{ display: "flex", flexDirection: "column", flex: 1, minHeight: 0 }}>
      <div
        style={{
          display: "flex",
          justifyContent: "space-between",
          alignItems: "center",
          padding: "5px 10px",
          borderBottom: "1px solid var(--border)",
          fontSize: 11.5,
          color: "var(--muted)"
        }}
      >
        <span>{entries.length} 条记录</span>
        <div style={{ display: "flex", gap: 6 }}>
          {hasMore && (
            <button className="btn-ghost" onClick={onLoadMore}>
              加载更早
            </button>
          )}
          <button className="btn-ghost" onClick={onExportMarkdown} title="复制/导出对话 Markdown">
            <FileText size={12} />
            <span>导出 MD</span>
          </button>
          <button className="btn-ghost" onClick={onExportGif} title="导出本会话运行截图 GIF">
            <Film size={12} />
            <span>导出 GIF</span>
          </button>
        </div>
      </div>

      <div className="scroll-y">
        {entries.length === 0 && !streamingText && !streamingThinking && (
          <div style={{ textAlign: "center", padding: "32px 12px", color: "var(--muted)", fontSize: 12.5 }}>
            选择左侧/上方宿主会话，或用 Inspect Pro / 区域标注开启协同
          </div>
        )}

        {entries.map((entry) => {
          const isUser = entry.role === "user";
          const toolBlocks = entry.blocks.filter((b) => b.kind === "ToolCall" || b.kind === "ToolResult");
          const nonToolBlocks = entry.blocks.filter((b) => b.kind !== "ToolCall" && b.kind !== "ToolResult");

          return (
            <div key={entry.id} className={`msg ${isUser ? "user" : ""}`}>
              <div className="msg-role">
                <span>{isUser ? "你" : "Fufucode"}</span>
                <span>{entry.timestampUtc ? new Date(entry.timestampUtc).toLocaleTimeString() : ""}</span>
              </div>

              {toolBlocks.length > 0 && (
                <details className="tool-pill">
                  <summary>{toolBlocks.filter((b) => b.kind === "ToolCall").length || toolBlocks.length} 步工具调用</summary>
                  {toolBlocks.map((b, i) => (
                    <pre key={i}>
                      <strong>{b.toolName || b.kind}</strong>
                      {b.arguments ? `\n${b.arguments.slice(0, 800)}` : ""}
                      {b.output ? `\n→ ${b.output.slice(0, 800)}` : ""}
                    </pre>
                  ))}
                </details>
              )}

              {nonToolBlocks.map((b, i) => {
                if (b.kind === "Thinking" && b.text) {
                  return (
                    <details key={i} className="tool-pill">
                      <summary>思考过程</summary>
                      <pre style={{ whiteSpace: "pre-wrap" }}>{b.text}</pre>
                    </details>
                  );
                }
                if (b.kind === "Image" && b.data) {
                  return (
                    <img
                      key={i}
                      src={`data:${b.mimeType || "image/png"};base64,${b.data}`}
                      alt="attachment"
                      style={{ maxWidth: "100%", borderRadius: 6, marginTop: 4 }}
                    />
                  );
                }
                if (b.text) {
                  return (
                    <div
                      key={i}
                      className="msg-body"
                      dangerouslySetInnerHTML={{ __html: renderSafeMarkdown(b.text) }}
                    />
                  );
                }
                return null;
              })}
            </div>
          );
        })}

        {(streamingThinking || streamingText || activeTools.length > 0) && (
          <div className="msg" style={{ borderColor: "rgba(75, 188, 224, 0.45)" }}>
            <div className="msg-role">
              <span>Fufucode · 输出中</span>
              <Download size={11} className="dot-live" />
            </div>
            {streamingThinking && (
              <details className="tool-pill" open>
                <summary>思考中…</summary>
                <pre style={{ whiteSpace: "pre-wrap" }}>{streamingThinking}</pre>
              </details>
            )}
            {activeTools.map((t) => (
              <div key={t.toolCallId} className="banner-info" style={{ marginBottom: 4 }}>
                正在调用：<strong>{t.toolName}</strong>
              </div>
            ))}
            {streamingText && (
              <div className="msg-body" dangerouslySetInnerHTML={{ __html: renderSafeMarkdown(streamingText) }} />
            )}
          </div>
        )}
        <div ref={bottomRef} />
      </div>
    </div>
  );
}
