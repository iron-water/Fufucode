import React, { useEffect, useState } from "react";
import { RefreshCw, FileDiff } from "lucide-react";
import type { GitChangeFileDto, GitDiffHunkDto } from "../shared/protocol";

interface GitDiffPaneProps {
  projectPath: string | null;
}

export function GitDiffPane({ projectPath }: GitDiffPaneProps) {
  const [files, setFiles] = useState<GitChangeFileDto[]>([]);
  const [selectedFile, setSelectedFile] = useState<string | null>(null);
  const [hunks, setHunks] = useState<GitDiffHunkDto[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);

  const loadChanges = async () => {
    if (!projectPath) return;
    setLoading(true);
    setError(null);
    try {
      const res = await chrome.runtime.sendMessage({ t: "git:changes", project: projectPath });
      if (!res?.ok) throw new Error(res?.error || "获取 Git 变更失败");
      setFiles(res.data?.files ?? []);
      if (res.data?.error) setError(res.data.error);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setLoading(false);
    }
  };

  const loadDiff = async (file: string) => {
    if (!projectPath) return;
    setSelectedFile(file);
    setError(null);
    try {
      const res = await chrome.runtime.sendMessage({ t: "git:diff", project: projectPath, file });
      if (!res?.ok) throw new Error(res?.error || "读取 Diff 失败");
      setHunks(res.data?.hunks ?? []);
      if (res.data?.error) setError(res.data.error);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
      setHunks([]);
    }
  };

  useEffect(() => {
    setSelectedFile(null);
    setHunks([]);
    void loadChanges();
  }, [projectPath]);

  return (
    <div style={{ display: "flex", flexDirection: "column", flex: 1, minHeight: 0 }}>
      <div
        style={{
          display: "flex",
          alignItems: "center",
          justifyContent: "space-between",
          padding: "8px 10px",
          borderBottom: "1px solid var(--border)"
        }}
      >
        <div style={{ display: "flex", alignItems: "center", gap: 6, fontWeight: 600, fontSize: 12.5 }}>
          <FileDiff size={14} />
          <span>Git 只读变更审查 ({files.length})</span>
        </div>
        <button className="btn-ghost" onClick={loadChanges} disabled={loading}>
          <RefreshCw size={12} />
        </button>
      </div>

      {error && <div className="banner-warn" style={{ margin: 8 }}>{error}</div>}

      <div className="scroll-y" style={{ display: "flex", flexDirection: "column", gap: 6 }}>
        {!projectPath ? (
          <div style={{ fontSize: 12, color: "var(--muted)" }}>打开任一项目会话后查看本地 Git 变更。</div>
        ) : files.length === 0 ? (
          <div style={{ fontSize: 12, color: "var(--muted)" }}>工作区干净，无未提交变更。</div>
        ) : (
          files.map((f) => (
            <button
              key={f.path}
              className={`btn-ghost ${selectedFile === f.path ? "active" : ""}`}
              style={{ justifyContent: "space-between", width: "100%", textAlign: "left" }}
              onClick={() => void loadDiff(f.path)}
            >
              <span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{f.path}</span>
              <span style={{ fontSize: 11, flexShrink: 0 }}>
                <span style={{ color: "#34d399" }}>+{f.addedLines}</span>{" "}
                <span style={{ color: "#ef4444" }}>-{f.removedLines}</span>
              </span>
            </button>
          ))
        )}

        {selectedFile && hunks.length > 0 && (
          <div className="card-box" style={{ padding: 0, overflow: "hidden", marginTop: 6 }}>
            <div style={{ padding: "5px 8px", borderBottom: "1px solid var(--border)", fontSize: 11.5, fontWeight: 600 }}>
              {selectedFile}
            </div>
            <div style={{ maxHeight: 360, overflow: "auto", fontFamily: "Consolas, monospace", fontSize: 11.5 }}>
              {hunks.map((h, hi) => (
                <div key={hi}>
                  <div style={{ padding: "2px 8px", background: "var(--surface)", color: "var(--accent)" }}>{h.header}</div>
                  {h.lines.map((l, li) => {
                    const cls = l.kind === "Add" ? "diff-add" : l.kind === "Remove" ? "diff-rem" : "diff-ctx";
                    const sym = l.kind === "Add" ? "+" : l.kind === "Remove" ? "-" : " ";
                    return (
                      <div key={li} className={cls} style={{ padding: "1px 8px", whiteSpace: "pre" }}>
                        {sym} {l.text}
                      </div>
                    );
                  })}
                </div>
              ))}
            </div>
          </div>
        )}
      </div>
    </div>
  );
}
