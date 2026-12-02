import React from "react";
import { GitPullRequest, Bug, PlayCircle, Send } from "lucide-react";
import type { DevSiteContext } from "../shared/protocol";

interface SiteContextBarProps {
  context: DevSiteContext | null | undefined;
  onSendToChat: (kind: "triage" | "diff") => void;
}

export function SiteContextBar({ context, onSendToChat }: SiteContextBarProps) {
  if (!context) return null;

  const icon =
    context.kind === "pr" || context.kind === "mr" ? (
      <GitPullRequest size={13} />
    ) : context.kind === "issue" ? (
      <Bug size={13} />
    ) : (
      <PlayCircle size={13} />
    );

  return (
    <div
      style={{
        display: "flex",
        alignItems: "center",
        justifyContent: "space-between",
        gap: 8,
        padding: "5px 10px",
        background: "var(--accent-soft)",
        borderBottom: "1px solid rgba(75, 188, 224, 0.25)",
        fontSize: 12
      }}
    >
      <div style={{ display: "flex", alignItems: "center", gap: 6, minWidth: 0, overflow: "hidden" }}>
        {icon}
        <span style={{ whiteSpace: "nowrap", overflow: "hidden", textOverflow: "ellipsis", fontWeight: 500 }}>
          {context.label}
        </span>
      </div>
      <div style={{ display: "flex", gap: 5, flexShrink: 0 }}>
        <button className="btn-ghost" onClick={() => onSendToChat("triage")} title="采集本页上下文送入当前会话">
          <Send size={11} />
          <span>送入排查</span>
        </button>
        {(context.kind === "pr" || context.kind === "mr" || context.kind === "commit") && (
          <button className="btn-ghost" onClick={() => onSendToChat("diff")} title="在会话中结合本地 Diff 审查">
            本地审查
          </button>
        )}
      </div>
    </div>
  );
}
